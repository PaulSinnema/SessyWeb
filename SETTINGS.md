# Settings reference

Every setting on the **Settings** page in the SessyWeb UI, tab by tab, with its default and what it
does. These take effect immediately — no restart. Values that live in `appsettings.json` instead (the
ones you set once at install) are covered in [README.md](README.md#configuration-reference); the
planner maths behind the planning knobs is in [PLANNER.md](PLANNER.md).

> **Maintenance:** when a setting on the Settings page is added, removed or changed, update this file
> in the same change (and its default here). This file is meant to stay a complete mirror of the page.

## Management Settings

### Location

| Setting | Default | What it does |
| --- | --- | --- |
| **Latitude** | — | Your latitude. Used to compute sunrise and sunset (the solar window). You enter coordinates a second time here on top of `appsettings.json`; keep them the same. |
| **Longitude** | — | Your longitude, same purpose. |
| **Timezone** | `Europe/Amsterdam` | The timezone all planning and statistics run in. Lives only in the database, set here — not in `appsettings.json`. |

### Solar

| Setting | Default | What it does |
| --- | --- | --- |
| **Annual production (kWh)** | — | Your panels' expected yearly yield. Feeds the solar forecast scaling and the statistics. |

### Battery control

| Setting | Default | What it does |
| --- | --- | --- |
| **Battery control method** | P1 grid target | How the power reaches the batteries. *P1 grid target* (recommended): every battery runs in NOM and follows the grid target on the P1 meter; the Sessy firmware divides the power over the batteries itself, keeps them in balance and follows the real house load in real time. *Setpoint per battery*: SessyWeb sends each battery a fixed share (by nameplate) on the Open API, as before the P1 path; nothing balances the batteries then, their state of charge can drift apart, and the setpoint only changes once per control cycle. Zero Net Home stays NOM in both; Hold reserve follows the solar surplus every 5 s in both. |
| **Optimization strategy** | Profit maximization | How the planner weighs its goal: *Profit maximization* (trade for the best financial result), *Self-consumption* (favour using your own solar over exporting), *Balanced*, or *Battery saving* (cycle the battery less). |
| **Minimum reserve (%)** | 0 | Percent of capacity the planner never discharges below. Not needed to protect the cells (the batteries' BMS does that) nor for the night (the planner weighs covering the house at night against selling in the evening peak itself). Set it only to hold energy back on purpose; every percent above 0 is capacity the planner cannot use. |
| **Throttle fallback (%)** | 0 (= 80%) | Power cap used only until the battery's power has been measured (charge taper, discharge capability per state of charge). Once measured those take over; the Statistics chart *Battery power vs state of charge* shows what the planner assumes. Assuming no throttle would make the planner ask for power the battery cannot deliver. |
| **Round-trip efficiency fallback (%)** | 0 (= 90%) | Round-trip energy efficiency used until enough charging/discharging is measured — how much stored energy comes back out, which decides whether arbitrage pays at all. The planner derives the one-way efficiencies as its square root. Distinct from the throttle, which limits power. |
| **Charged in control** | Off | When on, SessyWeb hands driving to Charged and sends no commands itself. Untick it to let SessyWeb drive. |
| **Manual override** | Off | When on, you set the charging / discharging / Zero Net Home hours by hand (fields below) instead of letting the planner decide. |
| **Manual charging / discharging / Zero Net Home hours** | — | Only shown with **Manual override** on: the hours to force each mode. |

### Advanced planning parameters

A **Reset to defaults** button restores this whole block. See [PLANNER.md](PLANNER.md) for the maths.

| Setting | Default | What it does |
| --- | --- | --- |
| **Cycle cost source** — *Calculate from investments* | Off (use fixed) | On: the wear cost per kWh is derived from the battery investments (cost / capacity / cycles). Off: the planner uses the **Fixed cycle cost** below. |
| **Fixed cycle cost (€/kWh)** | 0.04 | Fixed battery wear cost per kWh, used when *Calculate from investments* is off. 0 disables the wear penalty entirely (trade on every profitable spread); higher makes the planner more cautious about cycling. |
| **Planning horizon (hours)** | 0 (no limit) | Quarters beyond this many hours are ignored by the solver, so discharge cannot be deferred to a distant peak. Typical values 24 or 36; 0 uses every quarter with a known price. |
| **Use predicted prices in the solver** | Off | *Off*: published prices only — predicted quarters extend the horizon for night coverage but are never traded. *Soft*: predicted quarters traded with a risk margin, so only wide spreads act. *Full*: predicted prices trusted like published ones. |
| **Predicted price risk margin (€/kWh)** | 0.05 | Only shown with *Soft*. Raises the buy and lowers the sell price on predicted quarters by this amount, so a predicted quarter is only arbitraged when the gain comfortably beats the price uncertainty. |
| **Future value discount (%/hour)** | 0.3 | Time preference: how much less a quarter is worth per hour of distance when placing stored energy, so a distant peak must be clearly better to win. 0 turns it off (a single distant peak can claim the whole battery). Only affects planning, not reported profit. Raise it if you trade on predicted prices. Learned nightly when self-learning is on. |
| **Allow carry-forward past the horizon** | Off | Lets the planner charge purely to hold energy past the end of its horizon, valued at the measured replacement cost. Without it, every charge must pair with a discharge the planner can already see. Changes what the battery buys, so it is off unless you switch it on. |
| **Replacement cost window (days)** | 30 | Only shown with carry-forward on. Trailing window the cheapest all-in buy price of each day is taken from. Longer = steadier but slower to react to a season change; shorter = follows the market but noisier. Incomplete days are skipped. |
| **Replacement cost percentile** | 25 | Only shown with carry-forward on. Which percentile of those daily-cheapest prices becomes the replacement cost. Keep it low — set too high and charging is always attractive, so the battery ends up full and idle. Also capped at the window's median buy price. |
| **Allow moving discharge between quarters** | Off | Lets the planner sell stored energy in an expensive quarter and, in return, not cover the house from the battery in a cheaper quarter later (the house imports there; shown as *Hold reserve*). The energy is already stored, so no round trip is lost; it only does so when it pays at least 1 cent per kWh after the efficiency loss of low-power quarters. Side effect: the battery reaches the minimum reserve more often and earlier in the evening. |
| **Learn the future value discount from measured forecast error** | Off | Nightly fit over 21 days of stored forecasts vs. what happened; overwrites **Future value discount** from the forecast drift with lead time. Writes nothing until it has enough history. A learned value hitting its bound is reported under Tips & Checks. **Last learned** shows when it last ran. |

### Diagnostics

| Setting | Default | What it does |
| --- | --- | --- |
| **Record planner solve inputs** | Off | When on, the planner writes its exact solve input (prices, battery spec, options, SOC bounds) to the **Export directory** on every rebuild, so a plan that looks wrong can be replayed. The `SESSY_RECORD_SOLVE_INPUTS` environment variable forces it on regardless. The directory must exist (in Docker: a mounted volume), otherwise nothing is written and a Tips & Checks warning is raised — it is never auto-created. |
| **Solve inputs to keep** | 20 | How many solve-input files to keep in the export directory; the oldest are pruned. 0 or less falls back to 20. |
| **Charged schedule history (days)** | 30 | Every read of Charged's schedule (the batteries' own plan) stores the quarters that changed in the `ChargedScheduleQuarters` table, so Charged's plan can be compared with ours afterwards — it is part of the Plan dump. Quarters older than this are pruned once a day. 0 or less falls back to 30. |
| **Export directory** | `/SessyController/Data/exports` | Absolute path solve-input files are written to. Must exist; in Docker it must be inside a mounted volume, otherwise files are lost when the container restarts. |
| **Developer options** | Off | Shows developer-only tooling. Off hides the **Plan dump** tab and the **Planner analyse** sidebar page; on reveals both (Plan dump with the past solve-input reconstruction; Planner analyse with the per-quarter plan analysis). |

### Estimated home energy needs per day (Wh), per month

Twelve values, one per month — your household's expected consumption **per day, in Wh** (e.g. 300 kWh
in October ≈ 9700 Wh/day). The last fallback of the consumption forecast: within about 24 hours the
planner uses comparable quarters from the past for the hourly weather forecast; beyond that the weather
model's day total for the daily forecast temperature. Only when neither is available (no weather, or less
than 60 days of history) is this value used, for the quarter's own month and spread over the day like a
usual day of that weekday.

### Statistics

| Setting | Default | What it does |
| --- | --- | --- |
| **Statistics from date (optional)** | empty (all data) | Cuts off everything before this date on the statistics pages. Leave empty to use all data. |

## User interface

### Language

| Setting | Default | What it does |
| --- | --- | --- |
| **Language** | English | Chosen with the two flags in the header bar (not on this page), stored with the settings. Language of the menus, titles and explanations: English or Nederlands. Numbers and dates keep the Dutch format either way. Applies to every browser that opens the application afterwards; the open page switches at once, without reloading. Pages not yet translated stay in English. |

### Navigation menu

| Setting | Default | What it does |
| --- | --- | --- |
| **Keep the menu expanded after clicking an item** | On | On: the menu stays as you left it (expanded menus keep their labels across pages). Off: every click folds it back to icons only. On a phone the expanded menu covers part of the page, so turn it off there if icons suit you. |

## Other tabs

These tabs manage data or expose tools rather than plain settings:

- **Investment Groups** — define groups (battery, solar, heat pump …) that the payback and
  return-on-investment figures are broken down by.
- **Investments** — the cost and, for the battery, the cycle life of each investment. Feeds the
  calculated cycle cost and the payback/ROI statistics.
- **Taxes** — what the government and grid operator charge (energy tax, VAT, netting, *Grid operator costs per year* = the grid operator's all-in amount from the bill, *Other grid operator costs per year* = anything not in that amount (normally 0), *Supplier fixed fee per year*,
  gas taxes), valid from a date. Together with the supplier below it turns a raw EPEX price into the
  all-in buy/sell price the planner and statistics use. All amounts excl. VAT.
- **Suppliers** — two grids. *Contracts*: which supplier applies from which date (the newest
  contract on or before a quarter counts, independent of the Taxes rows). *Energy suppliers*: just
  the name; expand a supplier to see its *terms* per start date, excl. VAT. When the terms change
  (e.g. Frank Energie's Slim Terugleveren switched on), add a terms row from that date — the
  contract stays the same. The newest terms on or before a quarter count. A new terms row starts as
  a copy of the newest one. Pre-filled: Zonneplan and Frank Energie.
  - *Purchase compensation* — what the supplier adds per kWh bought.
  - *Return delivery costs (positive)* — positive when the supplier deducts per kWh returned,
    negative when it pays a compensation.
  - *Solar bonus (%)* — paid on top for return delivery between sunrise and sunset. 0 = none.
  - *Bonus over market price + compensation* — on: the bonus is taken over market price plus return
    compensation and paid when that sum is positive (Zonneplan). Off: over the market price alone,
    paid when it is positive (Frank Energie).
  - *Compensation in daylight only* — the return compensation is only paid between sunrise and
    sunset, as part of the solar bonus (Zonneplan from 2027). Off = every quarter (Frank Energie).
  - *Bonus on battery export* — whether that bonus also counts for energy the home battery returns
    (Zonneplan: no). Off = only returned solar earns it.
  - *Supplier curtails at negative prices* — the supplier switches the inverter down itself (Slim
    Terugleveren). Hours with a negative selling price are then left out of the panel-ageing figure.
  - *Battery tax correction* — the supplier refunds the energy tax on grid electricity the battery
    stores and returns (only without netting, from 2027). The planner then counts the refund on
    grid-charged energy it returns; never on stored solar.
  A supplier that a contract uses cannot be deleted; deleting a supplier also deletes its terms.
- **Who's in control** — shows which controller is driving the batteries (SessyWeb, Charged, or the
  provider) and the handover state.
- **Tips & Checks** — diagnostics: configuration problems, stale data, and planner sanity checks. A
  badge on the tab flags errors (red) or warnings (orange).
- **Notifications** — a message queue of events raised by the app, each with a severity
  (Information, Warning, Error), newest first. Sources include backup success/failure, day-ahead
  price fetch (with source) success/failure, and weather and gas fetch failures; a failure clears
  itself once the operation succeeds again. Repeats never add a duplicate — they bump the existing
  entry and show a ×N counter. Filter by **Severity** and **Category**; delete one, delete all, or
  mark all read. A badge on the tab and the Settings menu flags unread errors (red) or warnings
  (orange). Persisted, so events raised while nobody was watching survive a restart.
- **Plan dump** (only shown when **Developer options** is on) — download a JSON snapshot for a chosen
  period with everything needed to analyse a plan (settings, investments, derived cycle cost, EPEX
  prices, taxes, planned and actual quarters, measured facts). Also reconstructs a past planner
  solve-input for the same period for replay. Built in memory and offered as a download; never written
  to disk.
- **SQL Console** — run SQL against the database. Statements separated by semicolons run in order in
  one transaction (a failure rolls everything back). Take a backup before anything destructive.
- **Container log** — the live application log in a scrollable window, with auto-scroll, a level
  filter, and copy/export. Keeps the most recent 1000 lines.
- **Credits** — acknowledgements.
