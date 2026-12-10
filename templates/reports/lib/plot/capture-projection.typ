#import "axes.typ": numeric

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

// Preserve source coordinates and separate capture attempts, units, and acquisition clocks.
#let capture-groups(run, include-incomplete: false) = {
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
  let values = groups.values()
  if include-incomplete { values }
  else { values.filter(group => group.rows.len() > 1 and group.rows.any(row => numeric(row.y))) }
}

#let project-plot(group) = {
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
}

#let drawable(group) = {
  if group.rows.len() < 2 { return false }
  let physical = str(group.coordinate-unit).trim() != ""
  group.rows.any(row => numeric(row.y) and (
    (numeric(row.start) and numeric(row.end)) or not physical or numeric(row.coordinate)
  ))
}
