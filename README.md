# Timesheet Autofill

Finds the days missing from your timesheet, and suggests what to log from your own Azure DevOps tasks and commits.

![The app showing the days of a week, the hours missing on each, and suggested tasks](docs/images/report.png)

*Made-up data.*

> **Status:** in development. It only reads: nothing is saved to your timesheet. It has been tested with made-up data, and is now being tried with real accounts.

## What it does

1. Reads your timesheet from Business Central, and finds working days with missing hours.
2. Looks in Azure DevOps for tasks you updated and commits you made on those days.
3. Leaves out tasks that are already filled in.
4. Shares the missing hours between the other tasks, using each task's estimate.
5. Lets you change or remove any suggestion.

The hours are estimates, because Azure DevOps does not record time spent. Always check them.

**A task counts as already filled** when it has hours on that same day, or when its hours on other days have reached its estimate. If it has some hours on other days, it is still suggested, and the app shows how many. Hours are counted from eight weeks before the period.

## How it fits together

```
Azure DevOps  ----------------->  Timesheet Autofill  <------  Business Central
(your tasks and commits)          (on your computer)           (the official timesheet)
```

The app needs a Business Central with web services for timesheets, holidays, projects, and project tasks that carry their DevOps ID. Standard Business Central does not include all of these. Their names differ between companies, so they are settings.

## Try it

You need the free [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
copy .env.example .env
dotnet run --project src/TimesheetAutofill.Web
```

On macOS or Linux, use `cp` instead of `copy`. Open <http://localhost:5080>. It starts with made-up data, so you need no accounts.

## Use your own data

1. Ask your Business Central administrator for the details of a Microsoft Entra app that may read it. Microsoft explains [how to set one up](https://learn.microsoft.com/dynamics365/business-central/dev-itpro/administration/automation-apis-using-s2s-authentication). Give it permission for only what this app reads. Ask for the names of the web services too.
2. In Azure DevOps, open **User settings**, then **Personal access tokens**. Create a token with only **Work Items (Read)** and **Code (Read)**.
3. In `.env`, set `DEMO_MODE=false` and fill in the required settings below.
4. Start the app again and select **Check my timesheet**.

## Settings

Every setting is an environment variable, or a line in a `.env` file that git ignores. [`.env.example`](.env.example) explains each one.

| Variable | What it is | Required | Secret |
|---|---|---|---|
| `DEMO_MODE` | `true` for made-up data, `false` for your own | No | No |
| `BC_TENANT_ID` | Your Microsoft Entra tenant | Yes | Keep private |
| `BC_ENVIRONMENT` | The Business Central environment | Yes | Keep private |
| `BC_COMPANY` | The company name in Business Central | Yes | Keep private |
| `BC_CLIENT_ID` | The ID of the Entra app | Yes | Keep private |
| `BC_CLIENT_SECRET` | The secret of the Entra app | Yes | **Yes** |
| `BC_EMPLOYEE_NO` | Your employee number | Yes | Keep private |
| `BC_SERVICE_EMPLOYEES`, `_TIMESHEETS`, `_LINES`, `_LINE_HOURS`, `_TASKS`, `_PROJECTS`, `_CALENDARS`, `_HOLIDAYS`, `_WORKING_HOURS` | What your Business Central calls each web service and its fields. All nine start with `BC_SERVICE`. | Yes | Keep private |
| `DEVOPS_ORGANIZATION` | The name after `dev.azure.com/` | Yes | Keep private |
| `DEVOPS_PAT` | Your read-only DevOps token | Yes | **Yes** |
| `DEVOPS_EMAIL` | Only if your DevOps email differs from the one in Business Central | No | Keep private |
| `DEVOPS_TASK_ESTIMATE_FIELDS`, `DEVOPS_BUG_ESTIMATE_FIELDS` | Only if your organization keeps estimates in its own fields | No | Keep private |
| `APP_PORT`, `APP_TIME_ZONE`, `APP_FULL_DAY_HOURS` | Replace the port, time zone or working hours | No | No |
| `APP_HOSTED` | `true` on a server | No | No |
| `APP_ACCESS_KEY` | A password for a hosted copy, 16 characters or more | If hosted | **Yes** |

A variable set on the computer wins over the same one in `.env`. If the two differ, the app says so when it starts.

### If Azure DevOps refuses the token

The message says what the app tried to read, the status, and where the token came from. Check these in order:

1. **Restart the app** after changing `.env`. It is read only at the start.
2. **An old value on your computer.** If the message says the token came from an environment variable, remove that variable, or change it there.
3. **The organization.** The token must be made for the one in `DEVOPS_ORGANIZATION`.
4. **The permissions.** It needs **Work Items (Read)** and **Code (Read)**.

## Privacy and safety

- **The employee number is not an access check.** It only selects whose timesheet is read. Anyone who has the Business Central secret can change it, so protect that secret.
- The app stops if the employee and the DevOps account have different email addresses, unless you set `DEVOPS_EMAIL`. This catches typing mistakes.
- Your data stays between your computer, Business Central, Azure DevOps and Microsoft sign-in.
- Your draft is kept in memory, and is gone when the app closes.
- Each person runs their own copy with their own settings. Never share your `.env`.

## Working on the code

```
dotnet test
```

| Folder | What is in it |
|---|---|
| `src/TimesheetAutofill.Core` | The rules, with no network calls |
| `src/TimesheetAutofill.Clients` | Reading Business Central and Azure DevOps |
| `src/TimesheetAutofill.Web` | The pages and settings |
| `tests/TimesheetAutofill.Tests` | Tests, which need no accounts |

Before you commit, check that nothing private is included: no tokens, real addresses, company names or real timesheet data.
