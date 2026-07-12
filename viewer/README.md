# Economy Viewer

**This is NOT part of the main game.** It is a separate debugging tool for inspecting
simulation results from long-running headless tests (e.g. 1000y or 10K runs).

## Why it exists

The chart report (`src/Test/ChartReport.cs`) produces a single self-contained HTML file
with all clan/settlement data embedded inline. That works for short runs (~34MB for 1000
years), but becomes unusable for long runs — a 10K year report would be ~340MB and
browsers struggle to render it.

This viewer reads the JSON sidecar (`econ_report_NNNNy.json`) emitted alongside the HTML
and renders charts natively using ScottPlot — fast, responsive, no browser involved.

## Relationship to the main game

- **Separate `.csproj`** — does NOT compile into the game build
- **Separate target framework** — uses `net10.0-windows` (WinForms) instead of the
  game's `net10.0` (raylib)
- **Excluded from main build** — `EconomySim.csproj` has a `<Compile Remove>` rule
  for `viewer/**/*.cs`
- **Independent dependencies** — uses ScottPlot.WinForms; the game uses raylib-cs.
  These never mix.

The two projects share the JSON file format (defined in `src/Test/ChartReport.cs`
JSON export and consumed by `viewer/ReportData.cs`). Schema changes must be kept in sync
when ChartReport gains new fields.

## Running it

After a sim run produces `bin/Debug/net10.0/econ_report_<N>y_seed<S>.json`:

```
cd viewer
dotnet run
```

Then File → Open report → pick the JSON file.

Or pass the path on the command line:

```
dotnet run -- ../bin/Debug/net10.0/econ_report_1000y_seed42.json
```

## When to delete this folder

If the game ever needs to be packaged for distribution, exclude or delete `viewer/`
along with its README. It serves no purpose in a release build.
