#import "axes.typ": numeric

// Units determine the axis. Basis describes how each row supports that axis.
#let frequency-axis(unit, basis: "") = unit in ("Hz", "kHz", "MHz", "GHz") and basis not in (
  "Samples", "InstrumentComponents Samples", "MinMaxEnvelope", "InstrumentComponents MinMaxEnvelope",
  "InstrumentComponents NominalSweepPositions PeakBins",
)

#let domain-matches(unit, basis) = {
  if basis in ("PointSamples", "InstrumentComponents PointSamples", "InstrumentComponents PeakBins") {
    return frequency-axis(unit, basis: basis)
  }
  if basis in ("InstrumentComponents Samples", "InstrumentComponents MinMaxEnvelope", "InstrumentComponents NominalSweepPositions PeakBins") {
    return unit == "s"
  }
  true
}

#let capture-basis(basis) = {
  if basis == "InstrumentComponents PeakBins" { "nominal-peaks" }
  else if basis == "PeakBins" { "bins" }
  else if basis == "InstrumentComponents NominalSweepPositions PeakBins" { "nominal-time-bins" }
  else if basis in ("MinMaxEnvelope", "InstrumentComponents MinMaxEnvelope") { "minmax" }
  else if basis in ("PointSamples", "InstrumentComponents PointSamples", "Samples", "InstrumentComponents Samples") { "points" }
  else { "unspecified" }
}

#let use-minmax(basis, maximum) = basis == "minmax" or (basis == "unspecified" and numeric(maximum))

#let valid-interval(basis, start, end, value, maximum) = (
  numeric(start) and numeric(end) and end > start
  and (not use-minmax(basis, maximum) or (numeric(maximum) and numeric(value) and maximum >= value))
)

#let interval-start(basis, coordinate, start) = {
  if basis in ("nominal-peaks", "points") { return none }
  if numeric(start) { start }
  else if basis == "bins" and numeric(coordinate) { coordinate }
  else { none }
}

#let skipped(row) = lower(str(row.at("rowVerdict", default: row.at("RowVerdict", default: ""))).trim()) in ("na", "n/a", "skipped")

#let sample-rows(run) = {
  let rows = run.at("samples", default: none)
  if rows == none {
    rows = run.at("Samples", default: ())
  }
  if type(rows) != array {
    return ()
  }
  rows.filter(row => not skipped(row))
}

#let sample-field(s, camel, pascal) = {
  let v = s.at(camel, default: none)
  if v == none {
    v = s.at(pascal, default: "")
  }
  v
}

// Keep this check aligned with CaptureCoordinateContract for standalone raw run.json templates.
#let typed-frequency(table) = table in ("InstrumentComponents.Spectrum.v1", "InstrumentComponents.Spectrum.v2")

#let frequency-number(value) = {
  if numeric(value) { return value }
  if type(value) != str or value.match(regex("^[+-]?[0-9]+(\\.[0-9]+)?([eE][+-]?[0-9]{1,3})?$")) == none { return none }
  let result = float(value)
  if numeric(result) { result } else { none }
}

#let publication-matches(sample, basis, coordinate-unit, unit, capture-id) = {
  let publication = sample-field(sample, "instrumentResult", "InstrumentResult")
  if type(publication) != dictionary { return true }
  let table = sample-field(publication, "table", "Table")
  let kind = capture-basis(basis)
  if typed-frequency(table) {
    let parameters = sample-field(publication, "parameters", "Parameters")
    if type(parameters) != dictionary { return false }
    let representation = parameters.at("Representation", default: "")
    let amplitude = if table == "InstrumentComponents.Spectrum.v1" { "dBm" } else { parameters.at("AmplitudeUnit", default: "") }
    return (coordinate-unit == "Hz" and amplitude in ("dBm", "dBV") and amplitude == unit
      and capture-id == sample-field(publication, "publicationId", "PublicationId")
      and ((representation == "PointSamples" and basis in ("PointSamples", "InstrumentComponents PointSamples"))
        or (representation == "PeakBins" and kind == "nominal-peaks")))
  }
  if table == "InstrumentComponents.Waveform.v1" { return coordinate-unit == "s" and basis in ("Samples", "InstrumentComponents Samples") }
  if table == "InstrumentComponents.Envelope.v1" { return coordinate-unit == "s" and kind == "minmax" }
  if table == "InstrumentComponents.SpectrumTime.v1" {
    let parameters = sample-field(publication, "parameters", "Parameters")
    return (coordinate-unit == "s" and basis == "InstrumentComponents NominalSweepPositions PeakBins"
      and type(parameters) == dictionary and parameters.at("AmplitudeUnit", default: "") == unit
      and parameters.at("Representation", default: none) in (none, "PeakBins"))
  }
  if table in ("InstrumentComponents.Quantity.v1", "InstrumentComponents.Count.v1", "InstrumentComponents.Boolean.v1", "InstrumentComponents.Amplitude.v1") {
    return sample-field(sample, "isCapture", "IsCapture") != true
  }
  true
}

#let publication-extent(sample) = {
  let publication = sample-field(sample, "instrumentResult", "InstrumentResult")
  if type(publication) != dictionary or not typed-frequency(sample-field(publication, "table", "Table")) { return none }
  let parameters = sample-field(publication, "parameters", "Parameters")
  if type(parameters) != dictionary { return (none, none) }
  (frequency-number(parameters.at("StartFrequencyHz", default: none)),
    frequency-number(parameters.at("StopFrequencyHz", default: none)))
}

// Preserve source coordinates and separate capture attempts, units, and acquisition clocks.
#let capture-groups(run, include-incomplete: false) = {
  let groups = (:)
  let chunks = (:)
  let acquisitions = (:)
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
    let canonical-basis = if basis in ("PointSamples", "InstrumentComponents PointSamples") { "PointSamples" } else { basis }
    let series = repr((step, metric, unit, attempt, canonical-basis, capture-id, coordinate-unit, capture))
    let acquisition = if attempt != "" and capture-id != "" { repr((step, metric, attempt, capture-id)) } else { none }
    if acquisition != none {
      let previous = acquisitions.at(acquisition, default: (key: series, valid: true, extent: none))
      let extent = publication-extent(sample)
      acquisitions.insert(acquisition, (key: previous.key,
        extent: if previous.extent == none { extent } else { previous.extent },
        valid: previous.valid and previous.key == series and publication-matches(sample, basis, coordinate-unit, unit, capture-id)
          and (extent == none or previous.extent == none or extent == previous.extent)))
    }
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
        capture-id: capture-id, coordinate-unit: coordinate-unit, capture: capture, acquisition: acquisition, rows: ()))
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
  let values = groups.values().map(group => {
    let compatible = domain-matches(group.coordinate-unit, group.basis)
    let coordinates = group.rows.map(row => row.coordinate).filter(numeric)
    if (compatible and frequency-axis(group.coordinate-unit, basis: group.basis)
      and group.basis in ("PointSamples", "InstrumentComponents PointSamples", "PeakBins", "InstrumentComponents PeakBins")) {
      let basis = capture-basis(group.basis)
      let interval = group.rows.any(row => valid-interval(basis,
        interval-start(basis, row.coordinate, row.start), row.end, row.y, row.maximum))
      compatible = (coordinates.len() > 0 or interval) and coordinates.windows(2).all(pair => pair.first() < pair.last())
    }
    if group.acquisition == none { return group + (coherent: compatible,) }
    let state = acquisitions.at(group.acquisition)
    compatible = compatible and state.valid
    if compatible and state.extent != none {
      compatible = coordinates.len() > 0 and state.extent == coordinates.fold((coordinates.first(), coordinates.first()), ((lo, hi), x) =>
        (calc.min(lo, x), calc.max(hi, x)))
    }
    group + (coherent: compatible,)
  })
  if include-incomplete { values }
  else { values.filter(group => group.coherent and (group.capture or group.capture-id != "" or group.rows.len() > 1)
    and group.rows.any(row => numeric(row.y))) }
}

#let project-plot(group) = {
  let basis = capture-basis(group.basis)
  let physical = str(group.coordinate-unit).trim() != "" and group.rows.any(row => numeric(row.coordinate)
    or valid-interval(basis, interval-start(basis, row.coordinate, row.start), row.end, row.y, row.maximum))
  let mode = if physical { "numeric" }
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
      start: interval-start(basis, row.coordinate, row.start), end: row.end, maximum: row.maximum, received: row.received)
  })
  let limit(field) = if rows.any(row => numeric(row.at(field))) {
    rows.map(row => if numeric(row.x) and numeric(row.y) and numeric(row.at(field)) { (row.x, row.at(field)) } else { none })
  } else { none }
  group + (
    mode: mode, rows: rows,
    values: rows.map(row => row.y), points: rows.map(row => {
      if valid-interval(basis, row.start, row.end, row.y, row.maximum) {
        if use-minmax(basis, row.maximum) {
          ((row.start, row.y), (row.end, row.y), (row.end, row.maximum), (row.start, row.maximum), (row.start, row.y), none)
        } else { ((row.start, row.y), (row.end, row.y), none) }
      } else if basis in ("bins", "nominal-peaks", "nominal-time-bins") { ((row.x, row.y), none) }
      else if basis == "minmax" { (none,) }
      else { ((row.x, row.y),) }
    }).join(),
    lower: limit("low"), upper: limit("high"),
  )
}

#let drawable(group) = {
  if not group.at("coherent", default: true) or (group.rows.len() < 2 and not group.capture and group.capture-id == "") { return false }
  let physical = str(group.coordinate-unit).trim() != ""
  let basis = capture-basis(group.basis)
  group.rows.any(row => {
    if not numeric(row.y) { return false }
    let start = interval-start(basis, row.coordinate, row.start)
    let interval = valid-interval(basis, start, row.end, row.y, row.maximum)
    if basis == "minmax" { return interval }
    interval or not physical or numeric(row.coordinate)
  })
}
