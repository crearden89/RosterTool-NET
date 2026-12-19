# Instructions for GitHub Copilot

This is the .NET edition of Roster, an app for planning store hours and rosters: C# on .NET 10,
Blazor (interactive server), and EF Core 10 on SQL Server, or on a SQLite file for trying it on
one computer. It started as a port of a TypeScript app; `KNOWN-DIFFERENCES.md` lists where the
two now differ.

## Where things are

- `src/Roster.Engine`: the rules, as pure code, with no database, web, clock or files.
- `src/Roster.Data`: entities, `RosterDbContext`, migrations, the services around the engine, the
  file uploads and SPi reads (`Feeds/`), seed data and scheduled jobs.
- `src/Roster.Web`: the Blazor pages, one folder per area under `Features/<Area>/`, each with an
  `I<Area>Service` and an `<Area>Module` that registers it at start-up.
- `tests/Roster.Engine.Tests`, `tests/Roster.Data.Tests`, `tests/Roster.Web.Tests`: xUnit tests
  for each project; the page tests use bUnit.

`CONVENTIONS.md` has the naming rules. `README.md` covers running the app, sign-in, SPi and the
uploads.

## Build, test and run (Windows, PowerShell)

- The .NET SDK may be a portable copy in `$HOME\dotnet`. If `dotnet` is not found, first run this
  in that terminal: `$env:DOTNET_ROOT = "$HOME\dotnet"; $env:PATH = "$HOME\dotnet;$env:PATH"`
- Build: `dotnet build Roster.sln`
- Test, before calling any change done:
  `dotnet test Roster.sln --filter "Category!=Slow&Category!=SqlServer"`
- Run: `dotnet run --project src/Roster.Web`, then open http://localhost:5066. Stop the app before
  building or testing: while it runs, Windows locks its files and the build fails.

## Rules

1. **No company data in the repository.** That means staff names, employee IDs, real store names
   or codes, server names, IP addresses, connection strings, database or view names, and exported
   files. Tests and examples use invented values. Private settings go in user-secrets:
   `dotnet user-secrets set "<key>" "<value>" --project src/Roster.Web`.
2. **Styles.** Pages use Tailwind classes, compiled into `src/Roster.Web/wwwroot/css/app.css`,
   which is committed. The compiler is usually not installed, so a class that is not already in
   that file does nothing. Search `app.css` before using a class, and use one that is there. If a
   new class is really needed, say so and ask before installing the compiler
   (`tools/tailwind/install.ps1`). Once it is installed, building `src/Roster.Web` recompiles
   `app.css`, which is then committed with the change.
3. **Database changes.** Change the entity in `src/Roster.Data/Entities` (and its configuration in
   `Configurations/`), then run:

   ```powershell
   dotnet tool restore
   dotnet ef migrations add <Name> --project src/Roster.Data --startup-project src/Roster.Data
   dotnet ef migrations script -o src/Roster.Data/Migrations/Sql/roster-schema.sql --project src/Roster.Data --startup-project src/Roster.Data
   ```

   Then update the table count in `tests/Roster.Data.Tests/Migrations/ScriptTests.cs` and the
   migration count in `SqlServerSchemaTests.cs` beside it. A SQLite file gets new tables and
   columns when the app starts (`src/Roster.Data/SqliteDatabase.cs`), but nothing in it is ever
   renamed or removed, so add columns rather than renaming or dropping them.
4. **Numbers follow JavaScript.** The engine gives the same results as the TypeScript app: use
   `double`, never `decimal`; `Js.Round` (`src/Roster.Engine/Core/Js.cs`), never `Math.Round`;
   and stable sorts (`OrderBy`/`ThenBy`). `CONVENTIONS.md` has the full list. The parity tests
   (`tests/Roster.Engine.Tests/Parity`) compare the engine with results recorded from the
   TypeScript app. If a change of rule makes them fail, say which ones and why; never edit the
   recorded corpus to make them pass.
5. **Tests with every change.** Add or update tests for what changed, and run the tests above. A
   new code file starts with a comment saying why it exists: `// New: <why>.`
6. **Write differences down.** When the app starts to behave differently from the TypeScript app,
   add a line to `KNOWN-DIFFERENCES.md`.
7. **Plain words on screen.** Messages say what happened and what to do next, in short sentences,
   with Australian spelling (organisation, colour).
8. **Ask first** before adding a package, and leave committing and pushing to the person you are
   working with.
