using System.Globalization;
using System.Text.RegularExpressions;
using TimesheetAutofill.Clients;
using TimesheetAutofill.Core;

namespace TimesheetAutofill.Web;

/// <summary>Every setting, read from environment variables. The list is in .env.example.</summary>
public sealed partial record AppSettings(
    bool Demo, bool Hosted, int Port, string? AccessKey, BcOptions? Bc, DevOpsOptions? DevOps, ReportOptions Report,
    IReadOnlyList<RegularTask> Regular)
{
    private const int MinAccessKey = 16;

    /// <summary>Where Azure DevOps keeps estimates unless an organization has its own fields.</summary>
    private const string StandardEstimate = "Microsoft.VSTS.Scheduling.OriginalEstimate";

    /// <summary>An ID, or a domain such as example.onmicrosoft.com.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]*$")]
    private static partial Regex TenantName();

    /// <summary>Takes the name out of a copied address, such as https://dev.azure.com/name/project.</summary>
    private static string Organization(string text)
    {
        var address = OrganizationAddress().Match(text);
        return address.Success ? address.Groups["old"].Value + address.Groups["name"].Value : text.Trim('/').Split('/')[0];
    }

    [GeneratedRegex(@"^(https?://)?([^/@]+@)?(dev\.azure\.com/(?<name>[^/?#]+)|(?<old>[^./]+)\.visualstudio\.com)", RegexOptions.IgnoreCase)]
    private static partial Regex OrganizationAddress();

    /// <summary>Throws one message that lists everything wrong, so it can be fixed in one go.</summary>
    /// <param name="sourceOf">Where a setting came from, for error messages.</param>
    public static AppSettings Load(Func<string, string?> read, Func<string, string>? sourceOf = null)
    {
        var problems = new List<string>();

        string? Get(string name) => read(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

        string Required(string name)
        {
            if (Get(name) is { } value) return value;
            problems.Add($"{name} is not set.");
            return "";
        }

        bool Flag(string name)
        {
            if (Get(name) is not { } value) return false;
            if (bool.TryParse(value, out var on)) return on;
            problems.Add($"{name} must be true or false.");
            return false;
        }

        BcService Service(string name, string[] words)
        {
            var value = Required(name);
            try { if (value != "") return new BcService(value, words); }
            catch (UserFacingException ex) { problems.Add($"{name} {ex.Message}"); }
            return null!; // Never used: a problem was added, so loading stops below.
        }

        IReadOnlyList<string> Names(string name, params string[] usual) =>
            Get(name)?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? usual;

        var demo = Flag("DEMO_MODE");
        var hosted = Flag("APP_HOSTED");

        // Many free hosts choose the port themselves and pass it as PORT.
        var port = 5080;
        if ((Get("APP_PORT") ?? Get("PORT")) is { } portText && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
            problems.Add("APP_PORT must be a port number.");

        // Without a key, anyone who finds a hosted copy could read its owner's timesheet.
        var accessKey = Get("APP_ACCESS_KEY");
        if (hosted && (accessKey?.Length ?? 0) < MinAccessKey)
            problems.Add($"APP_ACCESS_KEY must be at least {MinAccessKey} characters when APP_HOSTED is true.");

        // Written as "Name: project, task; Name: project, task".
        var regular = new List<RegularTask>();
        foreach (var item in Get("REGULAR_TASKS")?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [])
        {
            // The last colon, because a name may hold one too.
            var colon = item.LastIndexOf(':');
            var numbers = item[(colon + 1)..].Split(',', StringSplitOptions.TrimEntries);
            if (colon < 1 || numbers.Length != 2 || numbers.Contains(""))
                problems.Add($"REGULAR_TASKS: write \"{item}\" as a name, a colon, the project number, a comma and the project task number.");
            else if (RegularTask.Problem(item[..colon].Trim()) is { } wrong) problems.Add($"REGULAR_TASKS: {wrong}");
            else regular.Add(new RegularTask(item[..colon].Trim(), numbers[0].ToUpperInvariant(), numbers[1].ToUpperInvariant()));
        }

        decimal? fullDay = null;
        if (Get("APP_FULL_DAY_HOURS") is { } hoursText)
        {
            if (decimal.TryParse(hoursText, NumberStyles.Number, CultureInfo.InvariantCulture, out var hours) && hours is > 0 and <= 24)
                fullDay = hours;
            else
                problems.Add("APP_FULL_DAY_HOURS must be a number from 0 to 24.");
        }

        var zone = Get("APP_TIME_ZONE");
        if (zone != null && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
            problems.Add("APP_TIME_ZONE is not a known time zone. Example: America/Toronto.");

        BcOptions? bc = null;
        DevOpsOptions? devOps = null;
        if (!demo)
        {
            bc = new BcOptions(
                Required("BC_TENANT_ID"), Required("BC_ENVIRONMENT"), Required("BC_COMPANY"),
                Required("BC_CLIENT_ID"), Required("BC_CLIENT_SECRET"), Required("BC_EMPLOYEE_NO"),
                BcServices.Load(Service));
            if (Get("BC_SAVE_TO") is { } saveTo)
            {
                bc = bc with { SaveTo = saveTo, Saving = BcServices.LoadSaving(Service) };
                if (bc.Services.Lines?.Has("type") == false)
                    problems.Add("BC_SERVICE_LINES must also name the fields for type, notes and absence code when BC_SAVE_TO is set. " +
                                 "Without them, a save would erase what is in them.");
            }

            if (bc.TenantId != "" && !TenantName().IsMatch(bc.TenantId))
                problems.Add("BC_TENANT_ID must be the tenant's ID or domain, not a web address.");

            devOps = new DevOpsOptions(
                Organization(Required("DEVOPS_ORGANIZATION")),
                Required("DEVOPS_PAT"),
                Names("DEVOPS_TASK_ESTIMATE_FIELDS", StandardEstimate),
                Names("DEVOPS_BUG_ESTIMATE_FIELDS", StandardEstimate),
                sourceOf?.Invoke("DEVOPS_PAT") ?? "the settings")
            {
                CompletedFields = Names("DEVOPS_COMPLETED_FIELDS")
            };
        }

        if (problems.Count > 0) throw new UserFacingException(string.Join(Environment.NewLine, problems));

        return new AppSettings(demo, hosted, port, accessKey, bc, devOps,
            new ReportOptions(Get("DEVOPS_EMAIL"), zone, fullDay), regular);
    }
}
