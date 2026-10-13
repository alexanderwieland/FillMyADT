# FillMyADT

A Windows desktop app (.NET 10, WPF host with BlazorWebView) that rebuilds a work day from local activity and turns it into time slots for the ADT (Arbeitsdokutool).

## Event sources

| Source | What it reads |
|---|---|
| Windows Events | System event log (Kernel-Power / Kernel-General / Power-Troubleshooter) to work out work start, lunch break and work end |
| Outlook Calendar | The day's meetings, via Outlook COM interop |
| Git History | Commits and branch switches (reflog) from configured or auto-discovered repositories |
| Edge History | Visited pages from the Microsoft Edge history database |

Each source can be turned on or off in the app's settings. Results are merged in priority order (Windows, Outlook, Git, others) and converted into time slots.

Git commits take their ticket from the commit message first, then commit refs. If neither contains a ticket, the source uses checkout/rebase history from the same repository to resolve the branch active at the event time. This also covers amended commits that no longer have branch refs; it does not substitute the current branch or the default repository's branch.

Git branch-switch scanning reads the requested date range rather than only the latest reflog entries. When branch switches are enabled, the recent-activity filter also checks reflog dates, so checkouts and rebases are included even when no current-branch commits fall within that range.

Work before the first checkout of a day belongs to the branch that checkout moved away from. A branch without a ticket in its name takes the ticket of the commits made on it that day, else of the branch it was entered from (not for `master`/`main`/`develop`). A stint of at most a quarter hour without a ticket (e.g. on `master` to pull) stays with the previous ticket. Commits whose author date lies outside the requested range (rebased or squashed later) are ignored.

Work gaps without events reuse descriptions only from events with the same ticket. Unticketed gaps do not borrow descriptions from ticketed commits elsewhere in the day.

Redmine new-ticket pages (`/issues/new`) followed within 30 minutes by the newly created ticket become a "Ticketerstellung und Beschreibung" slot (15 or 30 minutes).

## Requirements

- Windows
- .NET 10 SDK
- Git CLI on `PATH` (for the Git source)
- Microsoft Outlook (optional, for the calendar source)

## Build & run

```powershell
dotnet build FillMyADT.slnx
dotnet run --project FillMyADT\FillMyADT.csproj
```

## Logs

Serilog writes logs to `%LocalAppData%\FillMyADT\Logs\log-*.txt`, including how long each source takes.
