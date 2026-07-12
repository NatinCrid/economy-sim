# Understanding Economy Sim

A friendly explanation of what this project is and why it's interesting — no code required.

## The one-sentence version

Economy Sim drops **thousands of autonomous families** into a fantasy world and lets them
farm, trade, marry, fight, and die for centuries — then watches what kind of society emerges
when **nobody is in charge**.

## What's actually being simulated

Every family is an independent agent with its own inventory, (sometimes) a business, and
decisions to make. Around them runs a whole world:

- **People** — birth, traits, aging through life stages, marriage, and death (from hunger,
  disease, or old age).
- **An economy** — items, crafting recipes, businesses, resource nodes, and a real **market**
  (an order book) where goods are listed for sale and bought.
- **Clans & settlements** — families belong to clans; clans hold roles and territory. A few are
  landed; most are landless. Banditry happens when things get desperate.
- **Cultivators** — an elite minority, tracked individually, who climb through cultivation
  **realms** (Qi Condensation → Foundation Establishment → Core Formation → Nascent Soul → …).
  Everyone else is an ordinary **mortal**.
- **Time** — a deterministic, seeded clock. The *same seed* produces the *same* 1,000-year
  history every single run.

## The central design: two kinds of people

The population is deliberately split into two strata:

- **Mortals** — the large workforce that farms, mines, and hauls. Tracked in aggregate (this is
  where the big population numbers live).
- **Cultivators** — the elite few, tracked one by one, who rise through the realms and become the
  world's power and leadership.

This lets the simulation be *huge* (hundreds of thousands of mortals) while still telling
individual stories about the cultivators who matter.

## The interesting part: what emerges

Left to run, the economy tends to **condense** — a handful of families hoard wealth, the market
dries up, and landless families starve *even though the world is food-rich*. This isn't a bug:
it matches real results from **econophysics**, where conserved-exchange economies provably
concentrate all wealth onto a few agents unless something actively pushes back.

Studying that failure is the point. The current research direction is **neuroevolution** —
letting agents *learn* their strategies through selection over outcomes, instead of following
hand-written rules, to see whether learned behavior escapes the trap.

## What you can look at

Each run produces visual output:

- **An HTML report** — dashboards of population, births/deaths, age structure, and the
  food / cloth / silver economies over time, with tabs for regions, clans, settlements, trade,
  and cultivators.
- **A dynasty world map** — a top-down map you can scrub through the years, watching clans and
  dynasties expand, fracture, and collapse across the world's regions.

See [`USAGE.md`](USAGE.md) to run it yourself and open these views.
