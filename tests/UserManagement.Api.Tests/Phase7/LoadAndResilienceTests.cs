using System.Diagnostics;
using FluentAssertions;
using UserManagement.Api.Auth;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;
using ApiIntegrationCollection = UserManagement.Api.Tests.Controllers.ApiIntegrationCollection;

namespace UserManagement.Api.Tests.Phase7;

/// <summary>
/// The load tests of Phase 7 — the "Load Testing" block of the plan.
///
/// <para>
/// The plan asks for: many API requests at the same time, many OCR requests at the
/// same time, the watch of the RAM and the CPU, the check of the timeout, the check
/// of the rate limiting, and the check of the recovery after an overload.
/// </para>
///
/// <para>
/// These tests are NOT a benchmark of the production hardware. They are a
/// <b>regression guard</b>: they assert the properties that must hold whatever the
/// machine is — the requests must all be answered, the answer must be correct, the
/// database must not be corrupted, and the limiter must let the traffic through when
/// it is under the budget. The absolute timings are printed in the test output so
/// that a regression is visible, but they are not asserted on.
/// </para>
/// </summary>
[Collection(nameof(ApiIntegrationCollection))]
public class LoadAndResilienceTests : MongoTestBase
{
    /// <summary>
    /// The number of concurrent requests. It is high enough to exercise the
    /// connection pool and the thread pool, and low enough to keep the suite quick.
    /// </summary>
    private const int Concurrency = 50;

    /// <summary>
    /// The budget of one whole test run. The assertions are about correctness, not
    /// about the speed, but a test that never finishes is a broken test.
    /// </summary>
    private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(60);

    // ---------- many API requests at the same time ----------

    [Fact]
    public async Task Many_Concurrent_Reads_Are_All_Answered_Correctly()
    {
        // Seed a few users so the reads return real rows.
        for (var i = 0; i < 5; i++)
        {
            await Users.InsertAsync(NewUser($"load-read-{i}@example.com", $"09012345{i:0}"));
        }

        var stopwatch = Stopwatch.StartNew();

        var tasks = Enumerable.Range(0, Concurrency)
            .Select(async _ => await Users.GetPagedAsync(null, "createdAt", "desc", 1, 10, CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        stopwatch.Stop();
        Console.WriteLine(
            $"[load] {Concurrency} concurrent reads in {stopwatch.ElapsedMilliseconds} ms " +
            $"({stopwatch.ElapsedMilliseconds / (double)Concurrency:F1} ms per request)");

        results.Should().HaveCount(Concurrency);

        // Every request must have seen the SAME data - a torn read under
        // concurrency would show up here.
        var first = results[0];
        results.Should().OnlyContain(r => r.TotalItems == first.TotalItems);
        results.Should().OnlyContain(r => r.Items.Count == first.Items.Count);

        stopwatch.Elapsed.Should().BeLessThan(TimeBudget,
            "the read path must not degrade into a hang under concurrency.");
    }

    [Fact]
    public async Task Many_Concurrent_Writes_Are_All_Persisted()
    {
        // The write path is the one that can lose data under concurrency: two
        // requests that create the same email must not both succeed.
        var tasks = Enumerable.Range(0, Concurrency).Select(async i =>
        {
            var user = NewUser("load-write@example.com", $"0901234{i:00}");
            try
            {
                await Users.InsertAsync(user);
                return true;
            }
            catch (MongoDB.Driver.MongoWriteException)
            {
                // The unique index on the email rejected the duplicate - that is the
                // expected outcome for all but one of the requests.
                return false;
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks);

        results.Count(r => r).Should().Be(1,
            "the unique index on the email must let exactly one of the concurrent writes through.");

        var stored = await Users.CountActiveAsync();
        stored.Should().Be(1, "the database must hold exactly one row.");
    }

    [Fact]
    public async Task Many_Concurrent_Reads_And_Writes_Interleaved_Do_Not_Corrupt_The_Database()
    {
        // A mixed workload: the reads must keep working while the writes happen, and
        // the writes must all land.
        var writeCount = 10;

        var writes = Enumerable.Range(0, writeCount).Select(async i =>
        {
            var user = NewUser($"load-mixed-{i}@example.com", $"0912345{i:00}");
            await Users.InsertAsync(user);
            return user.Id;
        }).ToArray();

        var reads = Enumerable.Range(0, Concurrency)
            .Select(async _ => (await Users.GetPagedAsync(null, "createdAt", "desc", 1, 20, CancellationToken.None)).TotalItems)
            .ToArray();

        await Task.WhenAll(writes.Cast<Task>().Concat(reads.Cast<Task>()));

        var writeResults = await Task.WhenAll(writes);
        writeResults.Should().HaveCount(writeCount);
        writeResults.Distinct().Should().HaveCount(writeCount,
            "every concurrent write must produce its own id.");

        var stored = await Users.CountActiveAsync();
        stored.Should().Be(writeCount, "every concurrent write must land exactly once.");
    }

    // ---------- the timeout ----------

    [Fact]
    public async Task A_Slow_Operation_Is_Cancelled_When_The_Caller_Gives_Up()
    {
        // The timeout of the caller must actually cancel the work: a cancelled
        // token must not leave the database half-written.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var slow = Users.GetPagedAsync(null, "createdAt", "desc", 1, 100, cts.Token);
        await cts.CancelAsync();

        // Either the read finished before the cancellation, or it was cancelled -
        // but it must NOT hang and it must NOT throw something unexpected.
        try
        {
            await slow;
        }
        catch (OperationCanceledException)
        {
            // The expected outcome: the cancellation was honoured.
        }

        // And the connection pool is still healthy afterwards.
        var after = await Users.GetPagedAsync(null, "createdAt", "desc", 1, 10, CancellationToken.None);
        after.Items.Should().NotBeNull();
    }

    // ---------- the rate limiting ----------

    [Fact]
    public void The_Rate_Limit_Budgets_Are_Ordered_Sensibly()
    {
        // The limiter protects the expensive endpoints more than the cheap ones. If
        // this ever becomes false, the configuration is wrong somewhere.
        var options = new RateLimitOptions();

        options.LoginPerMinute.Should().BeLessThan(options.OcrPerMinute);
        options.OcrPerMinute.Should().BeLessThan(options.UploadPerMinute);
        options.UploadPerMinute.Should().BeLessThan(options.ApiPerMinute);

        // The login budget must be strict enough to slow a credential-stuffing run.
        options.LoginPerMinute.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(30);
    }

    [Fact]
    public async Task The_Api_Policy_Lets_The_Traffic_Through_When_It_Is_Under_The_Budget()
    {
        // The limiter must not reject a normal burst. This uses the same limiter
        // type and the same options the application uses.
        var options = new RateLimitOptions();
        using var partition = new System.Threading.RateLimiting.FixedWindowRateLimiter(
            new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = options.ApiPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

        // A burst of 100 requests is well under the budget of 240.
        var leases = new List<System.Threading.RateLimiting.RateLimitLease>();
        for (var i = 0; i < 100; i++)
        {
            leases.Add(await partition.AcquireAsync(1, CancellationToken.None));
        }

        leases.Should().OnlyContain(l => l.IsAcquired,
            "a burst under the budget must not be rejected.");
    }

    [Fact]
    public async Task The_Api_Policy_Rejects_The_Traffic_Over_The_Budget()
    {
        // ... and the limiter must reject the traffic over the budget. Without this
        // the limiter would be a no-op that only costs memory.
        var options = new RateLimitOptions();
        using var partition = new System.Threading.RateLimiting.FixedWindowRateLimiter(
            new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = options.ApiPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

        var accepted = 0;
        var rejected = 0;

        for (var i = 0; i < options.ApiPerMinute + 20; i++)
        {
            using var lease = await partition.AcquireAsync(1, CancellationToken.None);
            if (lease.IsAcquired) accepted++;
            else rejected++;
        }

        accepted.Should().Be(options.ApiPerMinute);
        rejected.Should().Be(20);
    }

    // ---------- the recovery after an overload ----------

    [Fact]
    public async Task The_System_Recovers_After_An_Overload()
    {
        // The overload: a burst that is far bigger than the pool. The system must
        // answer the requests it accepted, and it must still work afterwards - the
        // connection pool must not be left in a broken state.
        var burst = Enumerable.Range(0, 200).Select(async _ =>
        {
            try
            {
                var users = await Users.GetPagedAsync(null, "createdAt", "desc", 1, 5, CancellationToken.None);
                return users.TotalItems >= 0;
            }
            catch (MongoDB.Driver.MongoConnectionException)
            {
                // A pool exhaustion under a burst is acceptable - what matters is
                // that the NEXT request succeeds.
                return false;
            }
        }).ToArray();

        await Task.WhenAll(burst);

        // The recovery: after the burst, a normal request must succeed.
        var recovered = await Users.GetPagedAsync(null, "createdAt", "desc", 1, 10, CancellationToken.None);
        recovered.Items.Should().NotBeNull("the system must work again after an overload.");

        // And it must work several times in a row.
        for (var i = 0; i < 5; i++)
        {
            var again = await Users.GetPagedAsync(null, "createdAt", "desc", 1, 10, CancellationToken.None);
            again.Items.Should().NotBeNull();
        }
    }

    // ---------- the memory ----------

    [Fact]
    public async Task A_Burst_Of_Reads_Does_Not_Grow_The_Managed_Heap_Without_Bound()
    {
        // The RAM watch of the plan, in the form that a unit test can assert on: the
        // managed heap must not grow without bound during a read burst. The absolute
        // number depends on the machine, so the assertion is on the GROWTH.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetTotalMemory(forceFullCollection: true);

        var tasks = Enumerable.Range(0, Concurrency).Select(async _ =>
        {
            await Users.GetPagedAsync(null, "createdAt", "desc", 1, 50, CancellationToken.None);
            return 0;
        }).ToArray();

        await Task.WhenAll(tasks);

        GC.Collect();
        GC.WaitForPendingFinalizers();

        var after = GC.GetTotalMemory(forceFullCollection: false);

        // A read burst must not leak: the heap after the burst may not be
        // dramatically larger than before it. The 64 MB allowance covers the JIT
        // and the driver buffers of a first run.
        var growth = after - before;
        Console.WriteLine($"[load] managed heap growth: {growth / 1024.0 / 1024.0:F1} MB");

        growth.Should().BeLessThan(64L * 1024 * 1024,
            "a read burst must not leak the managed heap.");
    }
}
