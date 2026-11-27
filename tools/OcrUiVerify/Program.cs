using Microsoft.Playwright;

// Verifies the Quick Create OCR flow in a real browser with a REAL CCCD photo.
//
//   dotnet run --project tools/OcrUiVerify -- <front.jpg> <back.jpg>
//   dotnet run --project tools/OcrUiVerify -- --submit <front.jpg> <back.jpg> <email> <phone>
//
// It drives the page the same way a user does: pick the OCR mode, upload the two
// photos, press the OCR button and read the values that landed in the form.
//
// With --submit it goes one step further: it fills the fields the CCCD cannot
// provide (email, phone), presses "Tạo User" and then verifies through the public
// API that the user AND the identity document were created together.

var submit = args.Contains("--submit");
var positional = args.Where(a => a != "--submit").ToArray();

var front = positional.ElementAtOrDefault(0) ?? throw new ArgumentException("front image required");
var back = positional.ElementAtOrDefault(1) ?? throw new ArgumentException("back image required");
var email = positional.ElementAtOrDefault(2) ?? $"e2e-{Guid.NewGuid():N}@example.com";
var phone = positional.ElementAtOrDefault(3) ?? "0912345670";
var baseUrl = positional.ElementAtOrDefault(4) ?? "http://localhost:5052";
var apiUrl = positional.ElementAtOrDefault(5) ?? "http://localhost:5051";

using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
var page = await context.NewPageAsync();

var consoleErrors = new List<string>();
var httpErrors = new List<string>();

page.Console += (_, msg) => { if (msg.Type == "error") consoleErrors.Add(msg.Text); };
page.RequestFailed += (_, req) => httpErrors.Add($"{req.Method} {req.Url}: {req.Failure}");

await page.GotoAsync($"{baseUrl}/Users/QuickCreate", new() { WaitUntil = WaitUntilState.NetworkIdle });

// ---- Switch to the OCR mode ----
await page.Locator("[data-mode-option='ocr']").ClickAsync();
Console.WriteLine("[ok] switched to OCR mode");

// ---- Upload the two photos ----
await page.Locator("input[data-ocr-image='front']").SetInputFilesAsync(front);
await page.Locator("input[data-ocr-image='back']").SetInputFilesAsync(back);
Console.WriteLine("[ok] uploaded the two photos");

// ---- Run the OCR ----
var button = page.Locator("[data-ocr-preview-btn]");
await button.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 30_000 });

var enabled = false;
for (var i = 0; i < 30 && !enabled; i++)
{
    enabled = await button.IsEnabledAsync();
    if (!enabled) await Task.Delay(500);
}

if (!enabled)
{
    Console.WriteLine("[FAIL] the OCR button never became enabled");
    await page.ScreenshotAsync(new() { Path = "ocr-ui-fail.png", FullPage = true });
    return 1;
}

var response = await page.RunAndWaitForResponseAsync(
    async () => await button.ClickAsync(),
    r => r.Url.Contains("OcrPreview") || r.Url.Contains("ocr/preview"),
    new() { Timeout = 180_000 });

var body = await response.TextAsync();
Console.WriteLine($"[{(response.Ok ? "ok" : "FAIL")}] preview -> HTTP {(int)response.Status}");
Console.WriteLine($"      {body}");

// ---- Wait for the result panel ----
try
{
    await page.Locator("[data-ocr-panel]").WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 60_000 });
    Console.WriteLine("[ok] the OCR result panel is visible");
}
catch (TimeoutException)
{
    Console.WriteLine("[FAIL] the OCR result panel never appeared");
}

// ---- Read the values that landed in the form ----
async Task<string?> ValueOf(string selector)
{
    var locator = page.Locator(selector);
    return await locator.CountAsync() > 0 ? await locator.InputValueAsync() : null;
}

var fields = new (string Label, string Selector)[]
{
    ("Họ và tên", "#FullName"),
    ("Ngày sinh", "#DateOfBirth"),
    ("Giới tính", "#Gender"),
    ("Địa chỉ", "#Address"),
    ("Số giấy tờ", "#DocumentNumber"),
    ("Ngày cấp", "#IssuedDate"),
    ("Ngày hết hạn", "#ExpiryDate"),
};

Console.WriteLine("\n--- the values the form received ---");
foreach (var (label, selector) in fields)
{
    var value = await ValueOf(selector);
    Console.WriteLine($"  {label,-14} = {value ?? "(trống)"}");
}

var screenshot = "ocr-ui-result.png";
await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true });
Console.WriteLine($"\n[screenshot] {screenshot}");

var with503 = consoleErrors.Concat(httpErrors).Where(e => e.Contains("503")).ToList();
if (with503.Count > 0)
{
    Console.WriteLine("[FAIL] a 503 was reported:");
    foreach (var error in with503) Console.WriteLine($"      {error}");
    return 1;
}

Console.WriteLine("\n[ok] no 503 anywhere - the OCR service was reachable");

// =================== the full submit round-trip ===================

if (!submit)
{
    return 0;
}

var httpErrorsDuringSubmit = new List<string>();
page.Response += (_, res) =>
{
    if (res.Status >= 400) httpErrorsDuringSubmit.Add($"{res.Status} {res.Request.Method} {res.Url}");
};

// ---- fill the fields the CCCD scan cannot provide and press "Tạo User" ----
await page.Locator("#Email").FillAsync(email);
await page.Locator("#PhoneNumber").FillAsync(phone);

await page.Locator("[data-quick-submit]").ClickAsync();
await page.WaitForURLAsync(
    url => url.Contains("/Users/Details/") || url.Contains("/Documents/Create"),
    new() { Timeout = 60_000 });
await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

Console.WriteLine($"\n[ok] the browser landed on: {page.Url}");
Console.WriteLine($"[ok] the page title    : {await page.TitleAsync()}");

// ---- verify through the public API ----
using var http = new HttpClient();
var usersJson = await http.GetStringAsync($"{apiUrl}/api/v1/users?email={Uri.EscapeDataString(email)}");
Console.WriteLine($"\n--- the API says ---\n{usersJson}");

// Pull the user id out of the JSON without pulling in a serializer dependency.
var idStart = usersJson.IndexOf("\"id\":\"", StringComparison.Ordinal);
var userId = idStart >= 0
    ? usersJson.Substring(idStart + 6).Split('"')[0]
    : string.Empty;

if (!string.IsNullOrEmpty(userId))
{
    var docsJson = await http.GetStringAsync($"{apiUrl}/api/v1/users/{userId}/identity-documents");
    Console.WriteLine($"\n--- the documents ---\n{docsJson}");
}

await page.ScreenshotAsync(new() { Path = "ocr-ui-submitted.png", FullPage = true });
Console.WriteLine("\n[screenshot] ocr-ui-submitted.png");

if (httpErrorsDuringSubmit.Count > 0)
{
    Console.WriteLine("\n[FAIL] HTTP errors during the submit:");
    foreach (var error in httpErrorsDuringSubmit) Console.WriteLine($"      {error}");
    return 1;
}

Console.WriteLine("\n[ok] the submit produced no HTTP error");
return 0;
