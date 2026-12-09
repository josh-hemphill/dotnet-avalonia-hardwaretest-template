#import "/lib/sample-chart.typ": plotted-series, report-number, sample-field, sample-rows
#import "/lib/scientific-plot.typ": plot-axis, plot-trace, scientific-plot

#let measured-key = "diff-response.capture.ladder.measured"
#let reference-key = "diff-response.capture.ladder.golden"
#let score-key = "diff-response.curveScore"

#let exactly-one(rows, description) = {
  assert(rows.len() == 1, message: "Expected one " + description + ", found " + str(rows.len()) + ".")
  rows.first()
}

#let ladder-figure(run) = {
  let series = plotted-series(run, max-count: auto)
  let candidates = series.filter(s => s.metric == measured-key)
  if candidates.len() == 0 and run.result != "Passed" {
    return [Differential ladder unavailable. See the recorded run outcome and prerequisite results.]
  }

  // This plan runs one differential ladder per attempt. Treat retests or
  // duplicate capture families as ambiguous until the report declares which to show.
  let measured = exactly-one(candidates, "measured differential ladder")
  assert(measured.unit == "V" and measured.mode == "index" and str(measured.basis).trim() != ""
    and str(measured.attempt).trim() != "", message: "The measured ladder has incompatible or incomplete coordinates.")
  let reference = exactly-one(series.filter(s => s.metric == reference-key and s.step == measured.step
    and s.attempt == measured.attempt and s.unit == measured.unit and s.mode == measured.mode
    and s.basis == measured.basis), "compatible golden ladder")
  let score = exactly-one(sample-rows(run).filter(row =>
    sample-field(row, "metricKey", "MetricKey") == score-key
    and sample-field(row, "stepRunId", "StepRunId") == measured.attempt), "curve-score row")

  let station = run.at("events", default: ()).find(event => event.at("name", default: "") == "tables")
  let station-context = if station != none { station.at("label", default: "") } else { "" }
  scientific-plot(
    (plot-trace(measured.points, name: "Measured"), plot-trace(reference.points, name: "Golden")),
    x: plot-axis(label: "Sample index"),
    y: plot-axis(label: "Measured output", unit: "V"),
    lower: measured.lower,
    upper: measured.upper,
    shade-limits: true,
    palette: "mono",
    title: [Measured and golden differential ladder],
    caption: [Shading marks values outside the recorded point limits. The curve score below has its own verdict.],
    traceability: [
      Execution #measured.attempt · #measured.basis #linebreak()
      #measured.rows.first().stamp to #measured.rows.last().stamp #linebreak()
      #station-context
    ],
  )
  let final = measured.rows.last()
  [*Last point:* #report-number(final.y) V (#report-number(final.low) to #report-number(final.high) V) #linebreak()
  *Curve score:* #report-number(score.value) #score.unit (#score.rowVerdict) #linebreak()
  *Score limits:* #score.limitLow to #score.limitHigh #score.unit]
}
