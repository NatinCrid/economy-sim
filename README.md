# Economy Sim

An **agent-based simulation of an entire economy** — thousands of individual families
producing, trading, marrying, and dying across centuries — built to study how wealth and
markets behave when nobody is steering them. Written in **C# / .NET 10** (~28,000 lines).

> Status: **in development / research.** Not a finished product — a working simulation and
> analysis engine that I use to test economic ideas.

**New here?** Read [`docs/OVERVIEW.md`](docs/OVERVIEW.md) for what it is and why it's
interesting, and [`docs/USAGE.md`](docs/USAGE.md) to build it, run it, and read the output.

## What it models

Every family is an autonomous agent with an inventory, a business, and decisions to make.
On top of that sits a full world:

- **People & families** — birth, aging, traits, marriage, death (hunger, disease, old age).
- **Economy** — items, recipes, businesses, resource nodes, and an order-book **market**.
- **Clans & settlements** — landed vs landless, roles, territory, banditry.
- **Persistence** — deterministic runs (seeded), save/resume across thousands of years.

Each run emits a rich **HTML report** — population curves, births/deaths, age structure,
and the food / cloth / silver economies tracked year by year, with tabs for regions,
clans, settlements, trade, and more.

## The interesting result

Left alone, the simulated economy **condenses** — producers hoard, the market empties, and
landless families starve despite a food-rich world. I traced this against real econophysics
(Yard-Sale / Boghosian / Bouchaud–Mézard wealth-condensation models) and confirmed it's the
expected attractor for conserved-exchange economies. The current direction is replacing
rule-based agent decisions with **neuroevolution** — so behavior is *learned*, not authored,
with the intelligence manufactured by selection over outcomes rather than hand-written rules.

## Running it

Requires the **.NET 10 SDK**.

```bash
# Run a simulation and generate an HTML report (years, seed)
dotnet run -- --econ-test 500 42      # 500-year run, seed 42
```

This writes `econ_report_500y_seed42.html` — open it in any browser to explore the run.
Other modes: `--save-roundtrip <years> <seed>` and `--econ-resume <fromYears> <addYears> <seed>`
(continue a saved run for more years).

## Layout

```
Program.cs              Entry point + run modes
src/
  Characters/           People: traits, life stages, death causes
  Clans/  Cultivation/  Clans, roles, houses; cultivation realms & techniques
  Economy/              Items, recipes, businesses, market, resource nodes
  Sim/                  Systems: demographics, businesses, banditry, death, ...
  Persistence/          Save/load (JSON)
viewer/                 Separate desktop viewer (WinForms) for report data
```

## Author

**Kiarash Asefi** — [natincrid.github.io](https://natincrid.github.io) · kiasefi.g@gmail.com
