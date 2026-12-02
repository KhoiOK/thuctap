using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;

// =============================================================================
//  SeedAdmin — creates or resets the first administrator account.
//
//  WHY THIS TOOL EXISTS
//  The API can create a bootstrap administrator on the first start, but only when
//  the "accounts" collection is still EMPTY and only when the process is restarted
//  with the right configuration. In practice that is not enough:
//
//    - the account was created with a password that has to be changed -> the tool
//      resets it without a restart,
//    - the account got locked out -> the tool unlocks it,
//    - the account was deleted by mistake -> the tool recreates it,
//    - the operator wants a SECOND administrator.
//
//  The password NEVER appears on the command line (it would end up in the shell
//  history and in the process list). It is read from the environment variable
//  SEEDADMIN_PASSWORD, or it is asked interactively.
//
//  USAGE
//    dotnet run --project tools/SeedAdmin -- [options]
//
//    --mongo <uri>        MongoDB connection string
//                         (default: $MONGODB_URI, else mongodb://127.0.0.1:27017)
//    --database <name>    Target database (default: $MONGODB_DATABASE, else
//                         UserManagementDb)
//    --username <name>    Login name (default: $SEEDADMIN_USERNAME, else "admin")
//    --role <role>        Admin | User (default: Admin)
//    --user-id <guid>     Link the account to a person of the "users" collection
//    --reset              Reset the password of an existing account
//    --unlock             Clear the lockout of an existing account
//    --list               List the accounts and exit
//    --dry-run            Show what would happen, write nothing
// =============================================================================

var options = SeedOptions.Parse(args);

if (options.ShowHelp)
{
    SeedOptions.PrintHelp();
    return 0;
}

Console.OutputEncoding = Encoding.UTF8;

var connectionString = options.MongoUri;
var databaseName = options.DatabaseName;

Console.WriteLine("=========================================================");
Console.WriteLine(" SeedAdmin — quản lý tài khoản đăng nhập");
Console.WriteLine("=========================================================");
Console.WriteLine($"  Database   : {databaseName}");
Console.WriteLine($"  Username   : {options.Username}");
Console.WriteLine($"  Role       : {options.Role}");

// ---- list mode: no password needed ----
var settings = MongoClientSettings.FromConnectionString(connectionString);
settings.ServerSelectionTimeout = TimeSpan.FromSeconds(15);
settings.ConnectTimeout = TimeSpan.FromSeconds(15);

var client = new MongoClient(settings);
var db = client.GetDatabase(databaseName);
var accounts = db.GetCollection<AccountDocument>(MongoDbContext.AccountsCollection);

try
{
    if (options.List)
    {
        var all = await accounts
            .Find(Builders<AccountDocument>.Filter.Empty)
            .SortBy(a => a.UsernameNormalized)
            .ToListAsync();

        if (all.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("  (chưa có tài khoản nào)");
            return 0;
        }

        Console.WriteLine();
        Console.WriteLine($"  {all.Count} tài khoản:");
        foreach (var a in all)
        {
            var locked = a.LockedOutUntil is { } until && until > DateTime.UtcNow;
            Console.WriteLine($"   - {a.Username,-20} role={a.Role,-6} active={a.IsActive,-5} " +
                              $"locked={(locked ? "YES" : "no"),-4} failed={a.FailedLoginAttempts} " +
                              $"userId={(a.UserId?.ToString() ?? "-")}");
        }

        return 0;
    }

    var normalized = AccountRules.NormalizeUsername(options.Username);
    var existing = await accounts
        .Find(Builders<AccountDocument>.Filter.Eq(a => a.UsernameNormalized, normalized))
        .FirstOrDefaultAsync();

    // ---- the password ----
    string? password = null;
    if (!options.UnlockOnly)
    {
        password = ReadPassword();
        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("ERROR: mật khẩu không được để trống.");
            return 2;
        }

        var errors = AccountRules.ValidatePassword(password);
        if (errors.Count > 0)
        {
            Console.Error.WriteLine("ERROR: mật khẩu không đạt yêu cầu:");
            foreach (var e in errors) Console.Error.WriteLine($"  - {e}");
            return 2;
        }
    }

    if (options.DryRun)
    {
        Console.WriteLine();
        Console.WriteLine("  (DRY RUN — không ghi gì)");
        Console.WriteLine(existing is null
            ? $"  Sẽ TẠO tài khoản '{options.Username}' với role {options.Role}."
            : $"  SẼ CẬP NHẬT tài khoản '{options.Username}'.");
        return 0;
    }

    var now = DateTime.UtcNow;

    if (existing is null)
    {
        if (options.Reset || options.UnlockOnly)
        {
            Console.Error.WriteLine($"ERROR: tài khoản '{options.Username}' không tồn tại.");
            return 1;
        }

        var account = new AccountDocument
        {
            Id = Guid.NewGuid(),
            Username = options.Username,
            UsernameNormalized = normalized,
            PasswordHash = new PasswordService().Hash(password!),
            Role = options.Role,
            UserId = options.UserId,
            IsActive = true,
            FailedLoginAttempts = 0,
            LockedOutUntil = null,
            CreatedAt = now
        };

        await accounts.InsertOneAsync(account);
        Console.WriteLine();
        Console.WriteLine($"  ĐÃ TẠO tài khoản '{options.Username}' (role {options.Role}).");
    }
    else
    {
        var updates = new List<UpdateDefinition<AccountDocument>>
        {
            Builders<AccountDocument>.Update.Set(a => a.UpdatedAt, now)
        };

        if (!options.UnlockOnly)
        {
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.PasswordHash, new PasswordService().Hash(password!)));
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.FailedLoginAttempts, 0));
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.LockedOutUntil, null));
        }

        if (options.UnlockOnly)
        {
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.FailedLoginAttempts, 0));
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.LockedOutUntil, null));
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.IsActive, true));
        }

        if (options.Role is not null)
        {
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.Role, options.Role));
        }

        if (options.UserId is { } userId)
        {
            updates.Add(Builders<AccountDocument>.Update.Set(a => a.UserId, userId));
        }

        await accounts.UpdateOneAsync(
            Builders<AccountDocument>.Filter.Eq(a => a.UsernameNormalized, normalized),
            Builders<AccountDocument>.Update.Combine(updates));

        Console.WriteLine();
        Console.WriteLine($"  ĐÃ CẬP NHẬT tài khoản '{options.Username}'.");
    }

    // Every refresh token of the account is revoked: a password reset must kill the
    // sessions that were opened with the old password.
    var revoked = await db.GetCollection<RefreshTokenDocument>(MongoDbContext.RefreshTokensCollection)
        .UpdateManyAsync(
            Builders<RefreshTokenDocument>.Filter.Eq(t => t.AccountId,
                existing?.Id ?? (await accounts
                    .Find(Builders<AccountDocument>.Filter.Eq(a => a.UsernameNormalized, normalized))
                    .FirstAsync()).Id) &
            Builders<RefreshTokenDocument>.Filter.Eq(t => t.RevokedAt, null),
            Builders<RefreshTokenDocument>.Update.Set(t => t.RevokedAt, now));

    if (revoked.ModifiedCount > 0)
    {
        Console.WriteLine($"  Đã thu hồi {revoked.ModifiedCount} refresh token cũ.");
    }

    Console.WriteLine();
    Console.WriteLine("  Đăng nhập tại: /Account/Login");
    return 0;
}
catch (MongoException ex)
{
    Console.Error.WriteLine($"ERROR: không truy cập được MongoDB — {ex.Message}");
    return 1;
}

// ---------------------------------------------------------------------------
//  The password is read from the environment or asked interactively. It is NEVER
//  taken from the command line: a command line argument is visible in the process
//  list and ends up in the shell history.
// ---------------------------------------------------------------------------
static string? ReadPassword()
{
    var fromEnv = Environment.GetEnvironmentVariable("SEEDADMIN_PASSWORD");
    if (!string.IsNullOrEmpty(fromEnv))
    {
        return fromEnv;
    }

    if (Console.IsInputRedirected)
    {
        Console.Error.WriteLine(
            "ERROR: SEEDADMIN_PASSWORD chưa được đặt và stdin bị chuyển hướng. " +
            "Hãy đặt SEEDADMIN_PASSWORD rồi chạy lại.");
        return null;
    }

    Console.Write("  Mật khẩu: ");
    var password = ReadHidden();
    Console.WriteLine();
    return password;
}

static string ReadHidden()
{
    var buffer = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace)
        {
            if (buffer.Length > 0) buffer.Length--;
            continue;
        }
        if (!char.IsControl(key.KeyChar)) buffer.Append(key.KeyChar);
    }
    return buffer.ToString();
}

/// <summary>The parsed command line.</summary>
internal sealed class SeedOptions
{
    public string MongoUri { get; private set; } = string.Empty;
    public string DatabaseName { get; private set; } = "UserManagementDb";
    public string Username { get; private set; } = "admin";
    public string Role { get; private set; } = AppRoles.Admin;
    public Guid? UserId { get; private set; }
    public bool Reset { get; private set; }
    public bool UnlockOnly { get; private set; }
    public bool List { get; private set; }
    public bool DryRun { get; private set; }
    public bool ShowHelp { get; private set; }

    public static SeedOptions Parse(string[] args)
    {
        var options = new SeedOptions
        {
            MongoUri = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://127.0.0.1:27017",
            DatabaseName = Environment.GetEnvironmentVariable("MONGODB_DATABASE") ?? "UserManagementDb",
            Username = Environment.GetEnvironmentVariable("SEEDADMIN_USERNAME") ?? "admin"
        };

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            string Next(string name)
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"{name} cần một giá trị.");
                }
                return args[++i];
            }

            switch (arg)
            {
                case "-h":
                case "--help":
                    options.ShowHelp = true;
                    break;
                case "--mongo":
                    options.MongoUri = Next("--mongo");
                    break;
                case "--database":
                    options.DatabaseName = Next("--database");
                    break;
                case "--username":
                    options.Username = Next("--username");
                    break;
                case "--role":
                    options.Role = Next("--role");
                    break;
                case "--user-id":
                    options.UserId = Guid.Parse(Next("--user-id"));
                    break;
                case "--reset":
                    options.Reset = true;
                    break;
                case "--unlock":
                    options.UnlockOnly = true;
                    break;
                case "--list":
                    options.List = true;
                    break;
                case "--dry-run":
                    options.DryRun = true;
                    break;
                default:
                    throw new ArgumentException($"Tham số không hợp lệ: {arg}");
            }
        }

        if (!string.Equals(options.Role, AppRoles.Admin, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.Role, AppRoles.User, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"--role phải là '{AppRoles.Admin}' hoặc '{AppRoles.User}'.");
        }

        return options;
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
            SeedAdmin — tạo / đặt lại tài khoản quản trị của User Management.

            Dùng:
              dotnet run --project tools/SeedAdmin -- [tùy chọn]

            Tùy chọn:
              --mongo <uri>       Connection string MongoDB
                                  (mặc định: $MONGODB_URI, else mongodb://127.0.0.1:27017)
              --database <name>   Database đích (mặc định: $MONGODB_DATABASE, else UserManagementDb)
              --username <name>   Tên đăng nhập (mặc định: $SEEDADMIN_USERNAME, else "admin")
              --role <role>       Admin | User (mặc định: Admin)
              --user-id <guid>    Liên kết tài khoản với một người trong collection "users"
              --reset             Đặt lại mật khẩu của tài khoản đã có
              --unlock            Mở khóa tài khoản bị khóa (không đổi mật khẩu)
              --list              Liệt kê các tài khoản rồi thoát
              --dry-run           Chỉ hiển thị, không ghi gì
              -h, --help          Hiển thị trợ giúp

            Mật khẩu:
              Đặt trong biến môi trường SEEDADMIN_PASSWORD, hoặc nhập tay khi được hỏi.
              KHÔNG truyền mật khẩu qua command line (nó sẽ lọt vào process list và
              history của shell).

            Ví dụ:
              $env:SEEDADMIN_PASSWORD = "Admin@12345"
              dotnet run --project tools/SeedAdmin -- --username admin --role Admin
              dotnet run --project tools/SeedAdmin -- --list
            """);
    }
}
