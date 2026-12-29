# Timesheet Autofill

Shows your week from Business Central, and lets you fill the gaps by dragging in your own Azure DevOps tasks.

![A week of timesheet lines with the hours for each day, and a list of DevOps tasks to drag onto a day](docs/images/report.png)

*Made-up data.*

> **Status:** in development. It can save to a Business Central sandbox only. Until you switch saving on, it only reads, and the review list says what to enter by hand.

## What it does

1. Shows every line of your weekly timesheet, with its project, task, description, status and hours.
2. Lists the Azure DevOps tasks you updated, made commits for, or have assigned to you.
3. Lets you drag a task onto a day, or press **Add** and choose the day. It fills in the hours and starts the description with the task number. You can change both.
4. Can fill the whole week for you, using the completed hours on each task.
5. Keeps a list of the tasks you filled in. Mark one as done, and it is not offered again. If its completed hours grow later, it comes back highlighted, with only the extra hours.
6. Keeps your regular tasks, such as a break or a daily call, in a list of their own.
7. Lists everything you added. You can copy the list, or save it to your timesheet. You still submit in your usual portal.

**The hours come from the completed hours on your tasks.** When you drag a task onto a day, all its completed hours that are not on a timesheet yet go there. **Fill the gaps for me** uses the history instead: if you raised them from 2 to 5 on Tuesday, Tuesday gets 3 hours. A task with no completed hours gets an estimate instead, and the app says so. Always check the hours.

**The project and task are found for you.** The app looks for the project task with the same DevOps ID. If there is none, it follows the DevOps parents up to the story, feature or epic that a project is linked to. In that project it takes the task with the same name, or else suggests the one you used last. You choose only when none of this works. The review shows where every hour goes.

**Regular tasks are for work that is not in DevOps.** Select **Add a regular task** and pick its project task. Then drag it onto a day, or press **Add** and **Every day** to put it on each day that is still short. It gets the hours it had the last time, or 1 hour, and you type the right ones. To share a list, put it in `REGULAR_TASKS`. Each card shows the project number and project task number to use there.

**A task counts as already filled** when its logged hours have reached its completed hours, or its estimate if it has none. Hours are counted from eight weeks before the week shown.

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
4. Start the app again and select **Open this week**.

## Save to a sandbox

Saving is off until you switch it on. Try it in a Business Central sandbox. This version refuses an environment with "prod" in its name.

1. Set `BC_SAVE_TO` to the same name as `BC_ENVIRONMENT`.
2. Fill in `BC_SERVICE_SAVE`, and add the three extra fields to `BC_SERVICE_LINES`. `.env.example` explains both.
3. Make sure the Entra app may also change timesheets in that sandbox.
4. Start the app, add one task to one day, and select **Review**, then **Save to my timesheet**. Compare the week in your usual portal.

Before it saves, the app reads the week again, and stops if anything changed since you opened it. It sends your other open lines back unchanged, because Business Central deletes any it does not get. Then it reads the week once more and compares.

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
| `BC_SERVICE_EMPLOYEES`, `_TIMESHEETS`, `_LINES`, `_LINE_HOURS`, `_TASKS`, `_PROJECTS`, `_CALENDARS`, `_HOLIDAYS`, `_WORKING_HOURS` | What your Business Central calls each web service and its fields. All nine start with `BC_SERVICE`. The projects one has an optional fifth field. | Yes | Keep private |
| `BC_SAVE_TO` | The environment that may be saved to. Empty means the app only reads. | No | Keep private |
| `BC_SERVICE_SAVE` | The action that saves a week, and the words it uses | To save | Keep private |
| `DEVOPS_ORGANIZATION` | The name after `dev.azure.com/` | Yes | Keep private |
| `DEVOPS_PAT` | Your read-only DevOps token | Yes | **Yes** |
| `DEVOPS_EMAIL` | Only if your DevOps email differs from the one in Business Central | No | Keep private |
| `DEVOPS_TASK_ESTIMATE_FIELDS`, `DEVOPS_BUG_ESTIMATE_FIELDS` | Only if your organization keeps estimates in its own fields | No | Keep private |
| `DEVOPS_COMPLETED_FIELDS` | Only if the app does not find your completed hours. It looks for a field with a name such as Dev Completed or Completed Hours. | No | Keep private |
| `REGULAR_TASKS` | Regular tasks to share, as `Lunch break: P100, 1001; Daily call: P100, 1000` | No | Keep private |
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
- The app never submits, and never changes hours that are already on your timesheet.
- Your draft is kept in memory, and is gone when the app closes.
- The lists of filled tasks and regular tasks are kept in small files on your computer, with names, numbers and hours. On Windows they are in `%LOCALAPPDATA%\TimesheetAutofill`. They are never in the project folder. Delete a file to start a new list.
- Each person runs their own copy with their own settings. Never share your `.env`.

## Working on the code

```
dotnet test
```

| Folder | What is in it |
|---|---|
| `src/TimesheetAutofill.Core` | The rules, with no network calls |
| `src/TimesheetAutofill.Clients` | The connections to Business Central and Azure DevOps |
| `src/TimesheetAutofill.Web` | The pages and settings |
| `tests/TimesheetAutofill.Tests` | Tests, which need no accounts |

Before you commit, check that nothing private is included: no tokens, real addresses, company names or real timesheet data.
