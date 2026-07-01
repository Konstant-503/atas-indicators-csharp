# ATAS Indicators (C#)

Custom indicators for the [ATAS](https://atas.net) order-flow trading
platform, written in C#. Built as event loggers for systematic research —
they export structured candidate events to CSV for offline out-of-sample
analysis in Python, rather than just drawing on a chart.

## Indicators

- **AsiaBreakoutEventLogger.cs** — detects Asian-session range breakouts and
  logs every candidate (with context features) for unbiased downstream study.
- **AsiaBofEventLogger.cs** — detects false breakouts of the Asian range
  (breakout-and-fail) and logs them the same way.

The design point: the indicator *records* events without pre-filtering, so
the research question ("does this pattern have an edge?") is answered on the
full population in Python, not cherry-picked on the chart.

## Platform notes

- Targets the ATAS .NET 10 build (May 2026).
- Two gotchas that build-break on this version, handled here:
  - `VisualMode.Hidden` is unavailable → use `ShowZeroValue = false`.
  - the `Close[bar]` indexer is unavailable → use `GetCandle(bar).Close`.

## Build

Load the `.cs` files into an ATAS indicator project (or reference the ATAS
SDK) and compile. Exported CSVs pair with the study scripts in
`../systematic-trading-research`.
