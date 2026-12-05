// Offline sample chart helpers for HardwareTest reports (no @preview packages).
#import "plot/axes.typ": numeric
#import "scientific-plot.typ": scientific-plot, plot-trace
//
// Parse run.json then chart a series:
//   #let run = json("run.json")
//   #line-chart(samples-for(run, "VDC"), title: "VDC")
// Pin to a step:
//   #line-chart(samples-for(run, "VDC", step-path: "Sample Hardware Suite/Acquire VDC"), title: "Acquire VDC")

#let sample-rows(run) = {
  let rows = run.at("samples", default: none)
  if rows == none {
    rows = run.at("Samples", default: ())
  }
  if type(rows) != array {
    return ()
  }
  rows
}

#let sample-field(s, camel, pascal) = {
  let v = s.at(camel, default: none)
  if v == none {
    v = s.at(pascal, default: "")
  }
  v
}

#let samples-for(run, channel, step-path: none) = {
  let rows = sample-rows(run)
  let filtered = rows.filter(s => {
    let ch = str(sample-field(s, "channel", "Channel"))
    if lower(ch) != lower(channel) {
      return false
    }
    if step-path == none {
      return true
    }
    return str(sample-field(s, "stepPath", "StepPath")) == step-path
  })
  filtered.enumerate().map(((i, s)) => {
    let value = sample-field(s, "value", "Value")
    (i, if value in (none, "", "NaN", "Infinity", "-Infinity") { none } else { float(value) })
  })
}

#let channel-names(run, max-count: 4) = {
  let rows = sample-rows(run)
  if rows.len() == 0 {
    return ()
  }
  let seen = ()
  for s in rows {
    let ch = str(sample-field(s, "channel", "Channel"))
    if ch != "" and ch not in seen {
      seen.push(ch)
    }
    if seen.len() >= max-count {
      break
    }
  }
  seen
}

// Preserve source coordinates and separate capture attempts, units, and acquisition clocks.
#let plotted-series(run, max-count: 4, typed-cap: 0) = {
  let groups = (:)
  let chunks = (:)
  for sample in sample-rows(run) {
    let role = sample-field(sample, "displayRole", "DisplayRole")
    let value = sample-field(sample, "value", "Value")
    if lower(str(role).trim()) not in ("", "timeseries") { continue }
    let metric = sample-field(sample, "metricKey", "MetricKey")
    if str(metric).trim() == "" { metric = sample-field(sample, "channel", "Channel") }
    if str(metric).trim() == "" { continue }
    let step = sample-field(sample, "stepPath", "StepPath")
    let unit = sample-field(sample, "unit", "Unit")
    let attempt = sample-field(sample, "stepRunId", "StepRunId")
    let capture-id = sample-field(sample, "captureId", "CaptureId")
    let basis = sample-field(sample, "captureCoordinateBasis", "CaptureCoordinateBasis")
    let coordinate = sample-field(sample, "captureCoordinate", "CaptureCoordinate")
    let coordinate-unit = sample-field(sample, "captureCoordinateUnit", "CaptureCoordinateUnit")
    let capture = sample-field(sample, "isCapture", "IsCapture") == true
    let elapsed = sample-field(sample, "elapsedMs", "ElapsedMs")
    let index = sample-field(sample, "sampleIndex", "SampleIndex")
    let series = repr((step, metric, unit, attempt, basis, capture-id, coordinate-unit, capture))
    let chunk = 0
    if str(capture-id).trim() == "" {
      let last = chunks.at(series, default: (chunk: 0, elapsed: none, index: none))
      chunk = last.chunk
      if ((numeric(elapsed) and last.elapsed != none and elapsed < last.elapsed)
        or (numeric(index) and last.index != none and index < last.index)) {
        chunk += 1
        last.elapsed = none
        last.index = none
      }
      chunks.insert(series, (chunk: chunk,
        elapsed: if numeric(elapsed) { elapsed } else { last.elapsed },
        index: if numeric(index) { index } else { last.index },
      ))
    }
    let key = repr((series, chunk))
    if key not in groups {
      groups.insert(key, (metric: metric, step: step, unit: unit, attempt: attempt, basis: basis, chunk: chunk,
        capture-id: capture-id, coordinate-unit: coordinate-unit, capture: capture, rows: ()))
    }
    let low = sample-field(sample, "limitLow", "LimitLow")
    let high = sample-field(sample, "limitHigh", "LimitHigh")
    let stamp = sample-field(sample, "timestamp", "Timestamp")
    groups.at(key).rows.push((elapsed: elapsed, index: index, coordinate: coordinate,
      y: if numeric(value) { value } else { none }, low: low, high: high, stamp: stamp,
      received: sample-field(sample, "timestampIsHostReceipt", "TimestampIsHostReceipt") == true,
      start: sample-field(sample, "captureIntervalStart", "CaptureIntervalStart"),
      end: sample-field(sample, "captureCoordinateEnd", "CaptureCoordinateEnd"),
      maximum: sample-field(sample, "captureMaximum", "CaptureMaximum")))
  }
  let plots = groups.values().filter(group => group.rows.len() > 1 and group.rows.any(row => numeric(row.y)))
  if max-count != auto {
    if typed-cap > 0 {
      let typed(group) = str(group.basis).starts-with("InstrumentComponents ")
      let legacy = plots.filter(group => not typed(group))
      let instruments = plots.filter(typed)
      plots = legacy.slice(0, calc.min(max-count, legacy.len())) + instruments.slice(0, calc.min(typed-cap, instruments.len()))
    } else { plots = plots.slice(0, calc.min(max-count, plots.len())) }
  }
  plots.map(group => {
    let mode = if str(group.coordinate-unit).trim() != "" and group.rows.any(row => numeric(row.coordinate)) { "numeric" }
      else if group.rows.all(row => numeric(row.elapsed)) { "elapsed" }
      else if group.rows.all(row => numeric(row.index)) { "index" }
      else { "order" }
    let rows = group.rows.enumerate().map(((order, row)) => {
      let x = if mode == "numeric" { if numeric(row.coordinate) { row.coordinate } else { none } }
        else if mode == "elapsed" { row.elapsed / 1000.0 }
        else if mode == "index" { row.index }
        else if group.capture or group.capture-id != "" { order + 1 }
        else { order }
      (x: x, y: row.y, low: row.low, high: row.high, stamp: row.stamp,
        start: row.start, end: row.end, maximum: row.maximum, received: row.received)
    })
    let limit(field) = if rows.any(row => numeric(row.at(field))) {
      rows.map(row => if numeric(row.x) and numeric(row.y) and numeric(row.at(field)) { (row.x, row.at(field)) } else { none })
    } else { none }
    group + (
      mode: mode, rows: rows,
      values: rows.map(row => row.y), points: rows.map(row => {
        if numeric(row.start) and numeric(row.end) {
          if numeric(row.maximum) {
            ((row.start, row.y), (row.end, row.y), (row.end, row.maximum), (row.start, row.maximum), (row.start, row.y), none)
          } else { ((row.start, row.y), (row.end, row.y), none) }
        } else { ((row.x, row.y),) }
      }).join(),
      lower: limit("low"), upper: limit("high"),
    )
  })
}

// Existing templates can still call the simple helper. The first value is numeric X.
#let line-chart(points, title: "", width: 420pt, height: 150pt) = {
  if points.len() == 0 { return none }
  scientific-plot((plot-trace(points),), title: if title == "" { none } else { title }, width: width, height: height)
}

// Keep large and small values compact in numeric cells. Run evidence keeps full precision.
#let report-number(value) = {
  if not numeric(value) { return "—" }
  if value == 0 { return "0" }
  let magnitude = int(calc.floor(calc.log(calc.abs(value), base: 10)))
  if magnitude >= 5 or magnitude < -4 {
    let exponent = calc.clamp(magnitude, -307, 307)
    let coefficient = value / calc.pow(10.0, exponent)
    str(calc.round(coefficient, digits: 5)) + "e" + str(exponent)
  } else {
    str(calc.round(value, digits: calc.max(0, 7 - magnitude)))
  }
}

// Evaluated rows carry their own producer timestamps and verdicts.
#let evaluated-results(run) = {
  let rows = run.at("samples", default: ()).filter(row => row.at("rowVerdict", default: none) != none)
  if rows.len() > 0 [
    == Evaluated results
    #text(size: 8pt, table(
      columns: (2.5fr, 1fr, 1fr, 1fr, 0.65fr, 0.75fr, 1.5fr),
      inset: 4pt,
      table.header([Result], [Value], [Low], [High], [Unit], [Verdict], [Timestamp (UTC)]),
      ..rows.map(row => {
        let number(key) = report-number(row.at(key, default: none))
        let timestamp = row.at("timestamp", default: "").split("T")
        let time = timestamp.at(1, default: "").trim("+00:00", at: end)
        (
          {
            let key = row.at("metricKey", default: row.at("channel", default: "")).replace(".", ".\u{200b}")
            let label = row.at("metricDisplayName", default: none)
            if label == none or label == "" { key } else [#label #linebreak() #key]
          },
          number("value"),
          number("limitLow"),
          number("limitHigh"),
          row.at("unit", default: ""),
          row.at("rowVerdict"),
          [#timestamp.at(0) #linebreak() #time],
        )
      }).flatten(),
    ))
    #let events = run.at("events", default: ())
    #let provenance = events.filter(event => event.at("name", default: "") in ("procedure.source", "tables"))
    #let routes = events.filter(event => event.at("name", default: "") == "case.route")
    #if provenance.len() > 0 or routes.len() > 0 [
      == Procedure and capture provenance
      #for event in provenance [
        #text(size: 8pt, event.at("label", default: "")) #linebreak()
      ]
      #for event in routes {
        let execution = event.at("stepRunId", default: none)
        let sample = rows.find(row => row.at("stepRunId", default: "") == execution)
        if sample != none {
          let path = event.at("stepPath", default: "")
          let attempts = routes.filter(other => other.at("producerStepId", default: "") == event.at("producerStepId", default: none))
          let attempt = attempts.position(other => other.at("stepRunId", default: "") == execution)
          let config = events.find(mark => mark.at("name", default: "") == "case.configuration" and mark.at("stepRunId", default: "") == execution)
          let linked = rows.filter(row => row.at("stepRunId", default: "") == execution).map(row => row.at("metricKey", default: "")).join(", ")
          let capture = run.at("samples", default: ()).filter(point => point.at("stepRunId", default: "") == execution and point.at("sampleIndex", default: none) != none)
          text(size: 8pt, [
            *#path* · Attempt #(if attempt == none { 1 } else { attempt + 1 })
            #if config != none [ · #config.at("label", default: "")]
            #linebreak()
            #event.at("label", default: "") #linebreak()
            Execution #execution · #capture.len() capture points #linebreak()
            #linked.replace(".", ".\u{200b}")
          ])
          parbreak()
        }
      }
    ]
  ]
}


#let instrument-results(run) = {
  let rows = sample-rows(run).filter(row => row.at("instrumentResult", default: none) != none)
  if rows.len() > 0 [
    == Instrument result publications
    #if rows.any(row => row.instrumentResult.parameters.at("HardwareTestSimulation", default: "False") == "True") [
      *Simulation evidence.* Publications marked simulated use scripted interactions or synthetic data.
    ]
    #text(size: 8pt, table(
      columns: (2fr, 1.3fr, 1fr, 1.8fr), inset: 4pt,
      table.header([Operation], [Value or representation], [Status], [Publication ID]),
      ..rows.map(row => {
        let meta = row.instrumentResult
        let parameters = meta.parameters
        let status = row.at("instrumentStatus", default: none)
        let unit = row.at("unit", default: none)
        let value = if status == "Overload" { "—" }
          else if row.at("isCapture", default: false) {
            parameters.at("Representation", default: "Unreported") + if unit in (none, "") { "" } else { " (" + unit + ")" }
          }
          else if meta.table == "InstrumentComponents.Boolean.v1" { if row.at("instrumentBoolean", default: false) { "True" } else { "False" } }
          else if meta.table == "InstrumentComponents.Count.v1" { str(row.at("instrumentCount", default: int(row.value))) }
          else { report-number(row.value) + if unit == none { "" } else { " " + unit } }
        let suffix = if parameters.at("HardwareTestSimulation", default: "False") == "True" { " (simulated)" } else { "" }
        let operation = parameters.at("Operation", default: "") + suffix
        (operation, value, if status == none { "—" } else { status },
          meta.publicationId.replace("-", "-\u{200b}"))
      }).flatten(),
    ))
    The run record and publication CSV retain requested arguments and host-declared commissioning.
    Amplitude programming reports an observed setting. Acquisition intervals describe bounds within each bin.
  ]
}
