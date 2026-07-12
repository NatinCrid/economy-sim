# Running Economy Sim

How to build the simulation, run it, and read what it produces.

## Prerequisites

- **.NET 10 SDK**
- A modern **web browser** (to open the reports)

## Run a simulation

From the repository root:

```bash
dotnet run -- --econ-test <years> <seed>
```

Example — a 500-year run with seed 42:

```bash
dotnet run -- --econ-test 500 42
```

The first run compiles the project (~28k lines of C#), then simulates. When it finishes it
**prints the exact path** to the report it wrote, e.g.:

```
Chart report written to:
  HTML: .../bin/Debug/net10.0/saves/500y_seed42/report.html
  JSON: .../bin/Debug/net10.0/saves/500y_seed42/report.json
```

Open that `report.html` in a browser to explore the run.

> **Size note:** short runs (tens of years) make small, fast reports. Long runs (many
> centuries) embed a lot of data and produce large HTML files — those load slowly in a browser;
> use the desktop viewer (below) for the big ones.

## Run modes

| Command | What it does |
|---|---|
| `--econ-test <years> <seed>` | Run a fresh simulation and write a report. |
| `--save-roundtrip <years> <seed>` | Run, save, reload, and continue — a persistence check. |
| `--econ-resume <fromYears> <addYears> <seed>` | Load a prior run and continue it. e.g. `--econ-resume 60 40 42` → a 60-year run continued 40 more (100 total). |

Runs are **deterministic**: the same `<years>` and `<seed>` always produce the same history.
Change the seed to generate a different world.

## Reading the report

Tabs across the top of `report.html`:

- **Overview** — population, families, births/deaths, and food / cloth / silver totals.
- **Regions / Clans / Settlements** — who holds what, and how territory shifts.
- **Biz / Trade** — businesses and market activity.
- **Cultivators** — realm progression of the elite.
- **Performance** — run timings.

Hover any line on a chart to read its year-by-year values.

## The dynasty world map

The build output folder also contains **`world_map.html`**. Open it in a browser, click
**Load Report**, and pick a run's `report.html`. Then press play (or drag the scrubber) to
watch clans and dynasties rise and fall across the map over the years. The **Overlay** menu
recolors the map (by ownership, members, and so on).

## The desktop viewer (for big runs)

The **`viewer/`** folder is a small WinForms app (`EconomyViewer.csproj`) that loads a run's
`report.json` and plots it. It's the comfortable way to inspect very long runs whose HTML
report is too large to open smoothly in a browser.

## Troubleshooting

- **`dotnet` not found** → install the .NET 10 SDK and reopen your terminal.
- **Charts don't render** → the report loads Chart.js from a CDN; make sure you're online.
- **The browser struggles on a long run** → use the desktop viewer, or run fewer years.
