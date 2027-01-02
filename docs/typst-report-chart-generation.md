# Vector plots in Typst reports

HardwareTest ships an offline Typst module for numeric plots. It draws axes, traces, labels, markers, and masks as PDF paths and text. Use the module in a station report by importing `lib/scientific-plot.typ`. The built-in status and certification reports use it when **Include plots** is enabled. [Report templates](../templates/reports) · [Plot module](../templates/reports/lib/scientific-plot.typ)

## Arrange a report library

```text
{DataDirectory}/reports/
  test-report.typ
  lib/
    bench/
      figures.typ
      calibration/
        plot-settings.json
```

The main template can import `lib/bench/figures.typ`. That module can read `calibration/plot-settings.json` with a path relative to itself. HardwareTest includes regular files in the `lib` directory recursively, including `.typ` sources and assets such as JSON, CSV, and images. The same relative paths apply in an installed application and a local source build. Match import capitalization to the file names for portability. A station file at the same relative path as a bundled module takes precedence over that module. Older flat overrides of bundled top-level helpers, such as `reports/sample-chart.typ`, also work. [Report asset loader](../src/HardwareTest.Reporting.Pdf/TypstReportAssets.cs)

## Plot numeric traces

```typst
#import "lib/scientific-plot.typ": scientific-plot, plot-axis, plot-trace, plot-callout, plot-mask

#scientific-plot(
  (
    plot-trace(((0.001, 0.92), (0.004, 1.24), (0.012, 1.03)),
      name: "Measured", marker: "circle"),
    plot-trace(((0.001, 1.00), (0.004, 1.20), (0.012, 1.02)),
      name: "Golden", pattern: "dash"),
  ),
  x: plot-axis(label: "Time", unit: "s", domain: (0, 0.013)),
  y: plot-axis(label: "Voltage", unit: "V"),
  lower: 0.95,
  upper: ((0, 1.20), (0.006, 1.28), (0.013, 1.15)),
  masks: (plot-mask((0.006, 0.009), (0.95, 1.00)),),
  callouts: (plot-callout(0.004, 1.24, [Peak]),),
  width: 390pt, height: 132pt,
  title: [Settling response],
  caption: [Measured output against the acceptance envelope.],
  traceability: [Run #sys.inputs.runId · DUT #sys.inputs.dutSerial · capture A],
)
```

- Give each axis a physical unit and each trace numeric `(x, y)` pairs in those units. Set `scale: "log"` for a base-10 axis. Log domains and explicit ticks require positive values. `none` and invalid points create gaps. Linear axes can use a common SI prefix in the unit label, such as `Time (ms)`. Log ticks use engineering labels such as `1k` on an axis labeled `Frequency (Hz)`. Set `prefix: none` to use unscaled units or choose a multiple-of-three exponent for a fixed prefix on a linear axis.
- Omit `domain` for autoscaling or set the original numeric endpoints. Use `major: (values, …)` for explicit major ticks, and `minor: 0` to hide minor ticks and grid lines. The default log grid uses minor tick marks within decades. When compact formatting would repeat tick labels, add the offset printed next to the axis to each tick value. Explicit ranges clip tracks and masks at the plot boundary.
- `lower` and `upper` accept a constant or a sequence of numeric `(x, limit)` pairs in capture order. A `none` entry leaves a gap in the limit curve and shading. Shading follows each portion of a sweep in its own direction. The saved rows remain the source for acceptance verdicts. Set `shade-limits: false` to show the limit lines alone. Each `plot-mask` adds a rectangular excluded region in the original axis units.
- The default `palette: "mono"` uses grayscale with distinct trace dash patterns. `palette: "limited"` adds navy, brick, and dark green while retaining the patterns. Trace markers support `circle`, `square`, and `diamond`. `plot-callout` supports a label and an optional `(dx, dy)` length offset. Named traces and labeled limits appear in the legend, which can be hidden with `legend: false`.
- `width` controls the figure width and `height` controls the data rectangle. Both take absolute Typst lengths. `font-size`, `title`, `caption`, and `traceability` control presentation around that rectangle. Use the traceability footer for the source run, execution, time range, instrument configuration, or calibration revision.

## Plot stored run data

`lib/sample-chart.typ` exports `plotted-series(run, max-count: ...)`. Its results include `points`, `lower`, `upper`, `metric`, `step`, `unit`, `attempt`, `capture-id`, `basis`, `coordinate-unit`, and `mode`. Pass `max-count: auto` to select specific captures from the entire run by step, metric, execution ID, and acquisition ID. A `numeric` series uses the published physical X coordinates and unit. An `elapsed` series uses elapsed seconds, an `index` series uses the original sample indices, and an `order` series uses the recorded row order. Overlay captures with matching units and coordinate bases. [Run sample contract](../src/HardwareTest.Core/Runs/TestRunModels.cs) · [Capture projection](../templates/reports/lib/sample-chart.typ)

The built-in reports default to four eligible captures. [Station and program settings](session-fields-and-reports.md#set-plot-defaults-for-one-program) control the cap, ordering and frequency scale. For a capture without physical X coordinates, they use elapsed seconds when all rows have timing, then original sample indices, then labeled row order. They separate recorded acquisition IDs and split unidentified acquisitions when elapsed time or sample indices reset. The footer identifies the source run, execution, acquisition, sample count, coordinate basis, and recorded timestamps when available. Evaluated result rows retain their original verdicts and limits. [Status report](../templates/reports/test-report.typ) · [Certification report](../templates/reports/certification-report.typ)

A custom template can set the Y-axis title and request an envelope verdict. The following example displays one selected capture. Use `report-plots(run)` for the full section with station and program limits.

```typst
#import "lib/sample-chart.typ": plotted-series
#import "lib/plot/stored-capture.typ": stored-plot
#let run = json("run.json")
#let plots = plotted-series(run, max-count: auto)
#if plots.len() > 0 {
  stored-plot(run, plots.first(), log-frequency: true, y-label: "Amplitude", show-verdict: true)
}
```

Both `stored-capture.typ` and `spectrum-capture.typ` default to `y-label: "Value"`, `show-verdict: false` and `log-frequency: false`. The unit stays on the axis. A badge requires one saved Pass or Fail for the same Hz capture, execution, metric and unit and one matching envelope ID and revision with usable knots. The badge describes that envelope alone. Missing, ambiguous, errored or unresolved evidence gets no badge.

Log-frequency PointSamples show individual sites with no connecting segments. Above 200 points the sites use small filled monochrome dots. Inspect dense captures at the intended print size.

On a logarithmic frequency axis, a matched envelope supplies the golden and limit curves. The plot interpolates them in physical Hz before projection. Without a match, triangle tips mark the recorded lower and upper limits at each measured frequency. Missing limits leave gaps. The plot draws no lines or shading between row limits. Keep any station overrides of these modules and `scientific-plot.typ` on matching versions.

In Operator, open **Results → Waveforms → Plot options** to shade outside the primary point limits, use a logarithmic X axis on a numeric sweep, or save the selected waveform comparison as a vector PDF. A log X axis leaves gaps at nonpositive coordinates. The figure includes the selected overlays and primary limits, identifies the source runs and executions, and is saved as a separate inspection document. [Waveform figure template](../templates/reports/waveform-figure.typ)

## Rendering and regeneration

Typst runs inside the application and can draw the PDF again from the saved run and local report files. A destination station can install its own fonts, template, and library overrides. The issued PDF, signed run snapshot, and attestation sidecar are the records used for evidence verification. [Report compiler](../src/HardwareTest.Reporting/TypstReportService.cs) · [Attestation](../src/HardwareTest.Reporting/ReportAttestationService.cs)

The Operator's interactive charts use ScottPlot, and the separate C# sample exporter produces PNGs when called directly. Typst fits printed reporting because the same template controls figure sizing, captions, and vector output. A C# renderer could reuse mature interactive chart logic and would need a vector export and an asset contract tying each figure to its run, execution, and source data. [Operator plots](../src/HardwareTest.Widgets/MeasurementPlot/MeasurementPlotView.cs) · [PNG exporter](../src/HardwareTest.Core/Reporting/SamplePlotExporter.cs)
