#import "../scientific-plot.typ": scientific-plot, plot-axis, plot-trace

// Draw an individual capture from sample-chart.typ in the standard run reports.
#let stored-plot(run, capture) = {
  let x = if capture.mode == "elapsed" { plot-axis(label: "Elapsed time", unit: "s") }
    else if capture.mode == "index" { plot-axis(label: "Sample index", prefix: none) }
    else if capture.mode == "numeric" {
      let label = if capture.basis in ("InstrumentComponents Samples", "InstrumentComponents MinMaxEnvelope") { "Acquisition time" }
        else if capture.basis in ("InstrumentComponents PointSamples", "InstrumentComponents PeakBins") { "Frequency" }
        else { "Coordinate" }
      plot-axis(label: label, unit: capture.coordinate-unit)
    }
    else { plot-axis(label: "Sample order", prefix: none) }
  let run-id = run.at("runId", default: "")
  let trace-id = run.at("traceId", default: "")
  let basis = if capture.basis == "" { () } else { (capture.basis,) }
  let attempt = if capture.attempt != "" { "Execution " + capture.attempt }
    else if capture.mode != "order" { "Recorded segment " + str(capture.chunk + 1) + " (execution ID unavailable)" }
    else { "Execution ID unavailable" }
  let row-kind = if capture.basis == "InstrumentComponents MinMaxEnvelope" { " intervals" }
    else if capture.basis == "InstrumentComponents PeakBins" { " bins" }
    else { " samples" }
  let evidence = ("Run " + run-id, attempt, str(capture.rows.len()) + row-kind) + basis
  if capture.capture-id != "" { evidence.push("Capture " + capture.capture-id) }
  if trace-id != "" { evidence.push("Trace " + trace-id) }
  let stamps = capture.rows.map(row => row.stamp).filter(stamp => stamp != "")
  let stamp-kind = if capture.rows.any(row => row.at("received", default: false)) { "Received" } else { "Recorded" }
  scientific-plot((plot-trace(capture.points, name: capture.metric),),
    x: x, y: plot-axis(label: "Value", unit: capture.unit), lower: capture.lower, upper: capture.upper,
    height: 130pt, traceability: [
      #evidence.join(" · ")
      #if stamps.len() > 0 [ #linebreak() #stamp-kind #stamps.first() – #stamps.last() ]
    ],
  )
}
