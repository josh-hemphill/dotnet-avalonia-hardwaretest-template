#import "../scientific-plot.typ": scientific-plot, plot-axis, plot-trace

// Draw an individual capture from sample-chart.typ in the standard run reports.
#let stored-plot(run, capture) = {
  let x = if capture.mode == "elapsed" { plot-axis(label: "Elapsed time", unit: "s") }
    else if capture.mode == "index" { plot-axis(label: "Sample index", prefix: none) }
    else if capture.mode == "numeric" { plot-axis(label: "Coordinate", unit: capture.coordinate-unit) }
    else { plot-axis(label: "Sample order", prefix: none) }
  let run-id = run.at("runId", default: "")
  let trace-id = run.at("traceId", default: "")
  let basis = if capture.basis == "" { () } else { (capture.basis,) }
  let attempt = if capture.attempt != "" { "Execution " + capture.attempt }
    else if capture.mode != "order" { "Recorded segment " + str(capture.chunk + 1) + " (execution ID unavailable)" }
    else { "Execution ID unavailable" }
  let evidence = ("Run " + run-id, attempt, str(capture.points.len()) + " samples") + basis
  if capture.capture-id != "" { evidence.push("Capture " + capture.capture-id) }
  if trace-id != "" { evidence.push("Trace " + trace-id) }
  let stamps = capture.rows.map(row => row.stamp).filter(stamp => stamp != "")
  scientific-plot((plot-trace(capture.points, name: capture.metric),),
    x: x, y: plot-axis(label: "Value", unit: capture.unit), lower: capture.lower, upper: capture.upper,
    height: 130pt, traceability: [
      #evidence.join(" · ")
      #if stamps.len() > 0 [ #linebreak() Recorded #stamps.first() – #stamps.last() ]
    ],
  )
}
