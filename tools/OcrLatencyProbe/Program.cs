using System.Diagnostics;

var baseUrl = args.FirstOrDefault(a => a.StartsWith("--base-url="))?.Split('=', 2)[1]
              ?? "http://localhost:5051";
var microservice = args.FirstOrDefault(a => a.StartsWith("--microservice="))?.Split('=', 2)[1]
                   ?? "http://localhost:8100";
var iterations = int.TryParse(args.FirstOrDefault(a => a.StartsWith("--iterations="))?.Split('=', 2)[1],
    out var parsed) ? parsed : 3;

var frontPath = Path.Combine("..", "services", "paddleocr", "real", "front.jpg");
var backPath = Path.Combine("..", "services", "paddleocr", "real", "back.jpg");
if (!File.Exists(frontPath)) frontPath = Path.Combine("services", "paddleocr", "real", "front.jpg");
if (!File.Exists(backPath)) backPath = Path.Combine("services", "paddleocr", "real", "back.jpg");

var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };

Console.WriteLine(new string('=', 72));
Console.WriteLine("  .NET HttpClient latency probe");
Console.WriteLine(new string('=', 72));

// ---- 1. the health endpoint, over both host names ----
foreach (var host in new[] { "localhost", "127.0.0.1" })
{
    var url = $"{microservice.Replace("localhost", host)}/health";
    var samples = new List<double>();
    var status = System.Net.HttpStatusCode.OK;
    for (var i = 0; i < iterations; i++)
    {
        var started = Stopwatch.StartNew();
        using var response = await client.GetAsync(url);
        await response.Content.ReadAsByteArrayAsync();
        samples.Add(started.Elapsed.TotalMilliseconds);
        status = response.StatusCode;
    }

    Console.WriteLine($"  GET {url,-42} p50={Median(samples),8:F1} ms  status={status}");
}

// ---- 2. the full OCR call through the API ----
if (!File.Exists(frontPath))
{
    Console.WriteLine("  (the test images are missing - skipping the OCR call)");
    return 0;
}

var apiSamples = new List<double>();
var apiStatus = System.Net.HttpStatusCode.OK;
for (var i = 0; i < iterations; i++)
{
    using var form = new MultipartFormDataContent();
    form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(frontPath)), "frontImage", "front.jpg");
    form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(backPath)), "backImage", "back.jpg");
    form.Add(new StringContent("CCCD"), "documentType");

    var started = Stopwatch.StartNew();
    using var response = await client.PostAsync(
        $"{baseUrl.TrimEnd('/')}/api/v1/identity-documents/ocr/preview", form);
    await response.Content.ReadAsByteArrayAsync();
    apiSamples.Add(started.Elapsed.TotalMilliseconds);
    apiStatus = response.StatusCode;
}

Console.WriteLine($"  POST {baseUrl.TrimEnd('/')}/api/v1/identity-documents/ocr/preview".PadRight(48)
                  + $" p50={Median(apiSamples),8:F1} ms  status={apiStatus}");

return 0;

static double Median(List<double> values)
{
    var ordered = values.OrderBy(v => v).ToList();
    return ordered.Count % 2 == 1
        ? ordered[ordered.Count / 2]
        : (ordered[ordered.Count / 2 - 1] + ordered[ordered.Count / 2]) / 2;
}
