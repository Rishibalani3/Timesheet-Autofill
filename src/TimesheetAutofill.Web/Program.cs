using Microsoft.AspNetCore.Authentication.Cookies;
using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;
using TimesheetAutofill.Web;

var envFile = EnvFile.LoadNearest(Directory.GetCurrentDirectory());
foreach (var warning in envFile.Warnings) Console.Error.WriteLine(warning);

AppSettings settings;
try
{
    settings = AppSettings.Load(Environment.GetEnvironmentVariable, envFile.SourceOf);
}
catch (UserFacingException ex)
{
    Console.Error.WriteLine("Timesheet Autofill could not start. Fix these settings (see .env.example):");
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://{(settings.Hosted ? "0.0.0.0" : "127.0.0.1")}:{settings.Port}");

// On your own computer, only pages opened by this name may talk to the app.
if (!settings.Hosted) builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(settings.Report);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BcTokenCache>();
builder.Services.AddSingleton<DraftStore>();
builder.Services.AddSingleton(new TaskHistory(TaskHistory.PathFor(settings)));
builder.Services.AddSingleton(new RegularTasks(
    settings.Demo && settings.Regular.Count == 0 ? DemoData.Regular : settings.Regular, RegularTasks.PathFor(settings)));
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<SaveService>();

if (settings.Demo)
{
    builder.Services.AddSingleton<DemoData>();
    builder.Services.AddSingleton<ITimesheetSource>(s => s.GetRequiredService<DemoData>());
    builder.Services.AddSingleton<IActivitySource>(s => s.GetRequiredService<DemoData>());
}
else
{
    builder.Services.AddSingleton(settings.DevOps!);
    builder.Services.AddSingleton(settings.Bc!);
    builder.Services.AddHttpClient<ITimesheetSource, BcClient>(http => http.Timeout = TimeSpan.FromSeconds(60));
    builder.Services.AddHttpClient<IActivitySource, DevOpsClient>(http => http.Timeout = TimeSpan.FromSeconds(60))
        // Each request stands alone: no sign-in page is followed, and no cookie is carried to the next request.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
}

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(cookie =>
{
    cookie.LoginPath = "/Unlock";
    cookie.Cookie.SameSite = SameSiteMode.Strict;
    cookie.Cookie.SecurePolicy = settings.Hosted ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
});
builder.Services.AddAuthorization();
builder.Services.AddRazorPages(pages =>
{
    if (settings.AccessKey is null) return;
    pages.Conventions.AuthorizeFolder("/");
    pages.Conventions.AllowAnonymousToPage("/Unlock");
});

var app = builder.Build();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.MapRazorPages();

app.Lifetime.ApplicationStarted.Register(() =>
    Console.WriteLine($"Timesheet Autofill is ready at http://localhost:{settings.Port}{(settings.Demo ? " (made-up data)" : "")}"));
app.Run();
return 0;
