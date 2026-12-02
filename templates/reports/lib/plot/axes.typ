// A plot domain always uses the original numeric units. The transform is only for layout.
#let numeric(value) = type(value) in (int, float) and value == value and calc.abs(value) <= 1.7976931348623157e308

#let valid-axis-value(spec, value) = numeric(value) and (spec.scale != "log" or value > 0)

#let plot-axis(label: "", unit: "", scale: "linear", domain: none, major: auto, minor: 4, prefix: auto) = {
  assert(scale in ("linear", "log"), message: "Plot scale must be linear or log.")
  assert(type(minor) == int and minor >= 0 and minor <= 9, message: "Minor tick count must be an integer from 0 to 9.")
  assert(prefix in (auto, none) or (type(prefix) == int and calc.rem(prefix, 3) == 0 and calc.abs(prefix) <= 30),
    message: "Plot prefix must be auto, none, or an SI exponent from -30 to 30.")
  (label: label, unit: unit, scale: scale, domain: domain, major: major, minor: minor, prefix: prefix)
}

#let log10(value) = calc.log(value, base: 10)
#let power10(exponent) = calc.pow(10.0, exponent)
#let si-prefix(exponent) = ("q", "r", "y", "z", "a", "f", "p", "n", "µ", "m", "", "k", "M", "G", "T", "P", "E", "Z", "Y", "R", "Q").at(10 + int(exponent / 3))
#let engineering-exponent(value) = if value == 0 { 0 } else {
  3 * int(calc.floor((log10(calc.abs(value)) + 1e-12) / 3))
}

#let prefixable = ("m", "s", "g", "A", "V", "VRMS", "Vpp", "Hz", "Ω", "F", "H", "S", "W", "J", "Pa", "N", "C", "Wb", "T", "K")
#let normalized-unit(unit) = if lower(unit) in ("ohm", "ohms") { "Ω" } else { unit }

#let compact-number(value) = {
  if value == 0 { return "0" }
  let magnitude = int(calc.floor(log10(calc.abs(value))))
  if magnitude < -6 or magnitude > 10 {
    return str(calc.round(value / power10(calc.clamp(magnitude, -307, 307)), digits: 5)) + "e" + str(calc.clamp(magnitude, -307, 307))
  }
  str(calc.round(value, digits: calc.clamp(12 - magnitude, 0, 15)))
}

#let log-label(value, engineering) = {
  let exponent = engineering-exponent(value)
  if engineering and calc.abs(exponent) <= 30 {
    compact-number(value / power10(exponent)) + si-prefix(exponent)
  } else { compact-number(value) }
}

#let nice-step(span, target) = {
  let rough = span / calc.max(1, target - 1)
  if rough <= 0 { return span }
  let magnitude = power10(calc.clamp(int(calc.floor(log10(rough))), -307, 307))
  let factor = (1, 2, 2.5, 5, 10).find(value => value >= rough / magnitude)
  (if factor == none { 10 } else { factor }) * magnitude
}

#let interval-ticks(low, high, step) = {
  let first = calc.ceil(low / step - 1e-10)
  let count = int(calc.clamp(calc.floor(high / step + 1e-10) - first + 1, 0, 200))
  range(count).map(i => (first + i) * step)
}

#let resolve-axis(spec, values, target) = {
  let log = spec.scale == "log"
  let valid(value) = valid-axis-value(spec, value)
  let transform(value) = if log { log10(value) } else { float(value) }
  let inverse(value) = if log { power10(value) } else { value }
  let data = values.filter(valid).map(transform)
  let (low, high) = if spec.domain != none {
    assert(type(spec.domain) == array and spec.domain.len() == 2 and spec.domain.all(valid) and spec.domain.first() < spec.domain.last(),
      message: "Plot domain must be an increasing numeric pair, positive for a log axis.")
    spec.domain.map(transform)
  } else if data.len() == 0 {
    (0.0, 1.0)
  } else {
    let low = calc.min(..data)
    let high = calc.max(..data)
    let pad = if low == high { if log { 0.5 } else { calc.abs(low) * 0.08 + if low == 0 { 1 } else { 0 } } } else { (high - low) * 0.055 }
    (low - pad, high + pad)
  }
  let span = high - low
  assert(numeric(span) and span > 0, message: "Plot domain is too wide or narrow to scale.")
  let epsilon = span * 1e-10
  let in-domain(value) = value >= low - epsilon and value <= high + epsilon
  let log-decades = if log { interval-ticks(low, high, 1) } else { () }
  let decades = log and log-decades.len() >= 2
  let step = if decades { calc.max(1, calc.ceil(span / target)) } else { nice-step(span, target) }
  let majors = if spec.major == auto {
    interval-ticks(low, high, step)
  } else {
    assert(type(spec.major) == array and spec.major.all(valid), message: "Major ticks must be valid axis values.")
    spec.major.map(transform).filter(in-domain).sorted().dedup()
  }
  if spec.major == auto and majors.len() < 2 { majors = (low, high) }
  let minors = if spec.minor == 0 { () } else if decades {
    let per-decade = if spec.minor >= 4 { (2, 3, 4, 5, 6, 7, 8, 9) } else { (2, 5) }
    let first = int(calc.floor(low))
    let last = int(calc.ceil(high))
    // Wide domains keep a legible secondary decade grid instead of drawing hundreds of lines.
    if span > 10 { interval-ticks(low, high, calc.max(1, calc.ceil(span / 20))) } else {
      range(first, last).map(exponent => per-decade.map(m => exponent + log10(m))).flatten().filter(in-domain)
    }
  } else if spec.major == auto {
    interval-ticks(low, high, step / (spec.minor + 1))
  } else {
    majors.windows(2).map(((left, right)) => range(1, spec.minor + 1)
      .map(i => left + (right - left) * i / (spec.minor + 1))).flatten()
  }
  let unit = normalized-unit(spec.unit)
  let magnitude = calc.max(calc.abs(low), calc.abs(high))
  let exponent = if spec.prefix == none or log { 0 } else if spec.prefix == auto {
    if unit in prefixable { calc.clamp(engineering-exponent(magnitude), -30, 30) } else { 0 }
  } else { spec.prefix }
  let divisor = power10(exponent)
  let values = majors.map(inverse)
  let labels = if log { values.map(value => log-label(value, spec.prefix != none and unit in prefixable)) }
    else { values.map(value => compact-number(value / divisor)) }
  let offset = none
  if labels.dedup().len() < labels.len() {
    // Keep a shared offset on the axis and round the smaller tick values to their spacing.
    let origin = values.first()
    let relative = values.map(value => (value - origin) / divisor)
    let gaps = relative.windows(2).map(((a, b)) => b - a).filter(gap => gap > 0)
    if gaps.len() > 0 {
      let digits = calc.clamp(1 - int(calc.floor(log10(calc.min(..gaps)))), 0, 15)
      labels = relative.map(value => str(calc.round(value, digits: digits)))
      if labels.dedup().len() < labels.len() { labels = relative.map(str) }
    }
    if labels.dedup().len() == labels.len() { offset = origin / divisor } else {
      // If rescaling loses precision, retain the original units and values.
      exponent = 0
      labels = values.map(str)
    }
  }
  let shown-unit = si-prefix(exponent) + unit
  let label = if unit == "" {
    if exponent == 0 { spec.label } else { spec.label + " (×10^" + str(exponent) + ")" }
  } else if spec.label == "" { shown-unit } else { spec.label + " (" + shown-unit + ")" }
  if offset != none and offset != 0 { label += " · offset " + str(offset) }
  (
    valid: valid,
    position: value => (transform(value) - low) / span,
    from: inverse(low),
    to: inverse(high),
    label: label,
    majors: majors.zip(labels).map(((position, label)) => ((position - low) / span, label)),
    minors: minors.filter(value => not majors.any(major => calc.abs(major - value) <= epsilon))
      .map(value => (value - low) / span),
  )
}
