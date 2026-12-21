#import "../scientific-plot.typ": scientific-plot, plot-axis, plot-trace
#import "axes.typ": numeric
#import "capture-projection.typ": capture-basis, frequency-axis

#let has-envelope(run, capture) = (
  capture.coordinate-unit == "Hz" and frequency-axis(capture.coordinate-unit, basis: capture.basis)
  and run.at("spectrumEnvelopes", default: ()).any(use =>
    use.envelope.metricKey == capture.metric and use.envelope.unit == capture.unit)
)

// Only the acceptance result identifies which acquisition used this envelope.
#let spectrum-selection(run, capture) = {
  if (capture.coordinate-unit != "Hz" or not frequency-axis(capture.coordinate-unit, basis: capture.basis)
    or capture.capture-id == "" or capture.attempt == "" or not capture.at("coherent", default: true)) { return none }
  let results = run.at("spectrumEnvelopeResults", default: ()).filter(result =>
    result.at("captureId", default: none) == capture.capture-id
    and result.at("stepRunId", default: none) == capture.attempt
    and result.at("metricKey", default: none) == capture.metric
    and result.at("unit", default: none) == capture.unit)
  if results.len() != 1 or results.first().at("verdict", default: "") not in ("Pass", "Fail") { return none }
  let result = results.first()
  let uses = run.at("spectrumEnvelopes", default: ()).filter(use =>
    use.envelope.id == result.at("envelopeId", default: none) and use.envelope.revision == result.at("revision", default: none)
    and use.envelope.metricKey == capture.metric and use.envelope.unit == capture.unit)
  if uses.len() != 1 { return none }
  let envelope = uses.first().envelope
  let resolved = result.at("resolvedFrequency", default: none)
  if envelope.at("frequencyBinding", default: none) != none and resolved == none { return none }
  let knots = if resolved == none { envelope.knots } else { resolved.knots }
  if knots.len() < 2 { return none }
  (knots: knots, verdict: result.verdict, label: envelope.id + " revision " + str(envelope.revision))
}

// Subdivide log-X rendering in physical Hz so plotted scoring bounds follow the
// same interpolation. Fall back before rendering if the subdivision is too large.
#let curve(knots, field, subdivisions) = {
  let points = ()
  for (index, count) in subdivisions.enumerate() {
    let left = knots.at(index)
    let right = knots.at(index + 1)
    for part in range(count) {
      let fraction = if part == 0 { 0 } else {
        let ratio-log = calc.log(right.hz, base: 10) - calc.log(left.hz, base: 10)
        let hz = calc.pow(10.0, calc.log(left.hz, base: 10) + ratio-log * part / count)
        (hz - left.hz) / (right.hz - left.hz)
      }
      points.push((left.hz + fraction * (right.hz - left.hz),
        left.at(field) + fraction * (right.at(field) - left.at(field))))
    }
  }
  points.push((knots.last().hz, knots.last().at(field)))
  points
}

// Draw an individual capture from sample-chart.typ in the standard run reports.
#let stored-plot(run, capture, log-frequency: false, y-label: "Value", show-verdict: false) = {
  let spectrum = spectrum-selection(run, capture)
  let frequency = frequency-axis(capture.coordinate-unit, basis: capture.basis)
  let logarithmic = log-frequency and capture.mode == "numeric" and frequency
  let valid-log = (logarithmic and capture.points.filter(point => point != none and numeric(point.first())).all(point => point.first() > 0)
    and (spectrum == none or spectrum.knots.all(knot => knot.hz > 0)))
  let subdivisions = if spectrum == none { () }
    else if valid-log { spectrum.knots.windows(2).map(pair => {
      let decades = calc.log(pair.last().hz, base: 10) - calc.log(pair.first().hz, base: 10)
      calc.max(1, int(calc.ceil(32 * decades)))
    }) }
    else { range(spectrum.knots.len() - 1).map(_ => 1) }
  let use-log = valid-log and subdivisions.sum(default: 0) <= 16384
  if valid-log and not use-log { subdivisions = subdivisions.map(_ => 1) }

  let x = if capture.mode == "elapsed" { plot-axis(label: "Elapsed time", unit: "s") }
    else if capture.mode == "index" { plot-axis(label: "Sample index", prefix: none) }
    else if capture.mode == "numeric" {
      let label = if frequency { "Frequency" }
        else if capture.coordinate-unit == "s" and capture.basis in ("Samples", "InstrumentComponents Samples", "MinMaxEnvelope", "InstrumentComponents MinMaxEnvelope") { "Acquisition time" }
        else if capture.coordinate-unit == "s" and capture.basis == "InstrumentComponents NominalSweepPositions PeakBins" { "Nominal sweep position" }
        else { "Coordinate" }
      plot-axis(label: label, unit: capture.coordinate-unit, scale: if use-log { "log" } else { "linear" })
    }
    else { plot-axis(label: "Sample order", prefix: none) }
  let run-id = run.at("runId", default: "")
  let trace-id = run.at("traceId", default: "")
  let basis = if capture.basis == "" { () } else { (capture.basis,) }
  let attempt = if capture.attempt != "" { "Execution " + capture.attempt }
    else if capture.mode != "order" { "Recorded segment " + str(capture.chunk + 1) + " (execution ID unavailable)" }
    else { "Execution ID unavailable" }
  let kind = capture-basis(capture.basis)
  let row-kind = if kind == "nominal-peaks" { " nominal peaks" }
    else if kind == "minmax" { " intervals" }
    else if kind in ("bins", "nominal-time-bins") { " bins" }
    else { " samples" }
  let evidence = ("Run " + run-id, attempt, str(capture.rows.len()) + row-kind) + basis
  if capture.capture-id != "" { evidence.push("Capture " + capture.capture-id) }
  if trace-id != "" { evidence.push("Trace " + trace-id) }
  let stamps = capture.rows.map(row => row.stamp).filter(stamp => stamp != "")
  let stamp-kind = if capture.rows.any(row => row.at("received", default: false)) { "Received" } else { "Recorded" }
  // The scored point curve is linear in Hz. On a log axis, draw its measured sites
  // without suggesting that transformed-space lines are used for acceptance.
  let marker = if use-log and kind == "points" {
    if capture.points.len() > 200 { "dense-sites" } else { "sites" }
  } else { "none" }
  let traces = (plot-trace(capture.points, name: capture.metric, marker: marker),)
  if spectrum != none { traces.push(plot-trace(curve(spectrum.knots, "golden", subdivisions), name: "Golden nominal", pattern: "dash")) }
  let lower = if spectrum == none { capture.lower } else { curve(spectrum.knots, "lower", subdivisions) }
  let upper = if spectrum == none { capture.upper } else { curve(spectrum.knots, "upper", subdivisions) }
  // Row limits say nothing about the space between samples. Joining their
  // projected coordinates would imply interpolation in log frequency.
  if use-log and spectrum == none {
    for (bounds, label, symbol) in ((lower, "Lower limit", "lower-sites"), (upper, "Upper limit", "upper-sites")) {
      if bounds != none and bounds.any(point => point != none) {
        traces.push(plot-trace(bounds, name: label, marker: symbol))
      }
    }
    lower = none
    upper = none
  }
  scientific-plot(traces,
    x: x, y: plot-axis(label: y-label, unit: capture.unit), lower: lower, upper: upper,
    height: 130pt, traceability: [
      #evidence.join(" · ")
      #if spectrum != none [
        #linebreak() Envelope #spectrum.label
        #if show-verdict {
          let failed = spectrum.verdict == "Fail"
          box(inset: (x: 4pt, y: 1.5pt), stroke: 0.65pt + black, fill: if failed { black } else { white },
            text(weight: "bold", fill: if failed { white } else { black }, if failed { "FAIL" } else { "PASS" }))
        }
      ]
      #if spectrum == none and has-envelope(run, capture) [
        #linebreak() Golden nominal unavailable for this capture.
      ]
      #if logarithmic and not use-log [ #linebreak() Linear #capture.coordinate-unit used because this extent cannot be rendered on the log axis. ]
      #if stamps.len() > 0 [ #linebreak() #stamp-kind #stamps.first() – #stamps.last() ]
    ],
  )
}
