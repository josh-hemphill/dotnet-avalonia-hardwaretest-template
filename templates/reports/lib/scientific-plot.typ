// Offline, text-and-vector plots for test reports. Coordinates are in the units of plot-axis.
#import "plot/axes.typ": plot-axis, resolve-axis, numeric, valid-axis-value

#let site-markers = ("sites", "dense-sites", "lower-sites", "upper-sites")

#let plot-trace(points, name: "", pattern: auto, marker: "none") = {
  assert(pattern == auto or pattern in ("solid", "dash", "dot", "dash-dot", "long-dash"), message: "Unknown trace pattern.")
  assert(marker in ("none", "circle", "square", "diamond", ..site-markers), message: "Unknown trace marker.")
  (points: points, name: name, pattern: pattern, marker: marker)
}

#let plot-callout(x, y, label, offset: (8pt, -20pt)) = (point: (x, y), label: label, offset: offset)
#let plot-mask(x, y) = (x: x, y: y)

#let trace-patterns = ("solid", "dash", "dot", "dash-dot", "long-dash")
#let dashes = (solid: none, dash: (4pt, 2.6pt), dot: (1pt, 2.4pt), dash-dot: (5pt, 2.3pt, 1pt, 2.3pt), long-dash: (8pt, 3pt))
#let ink = luma(30)
#let major-grid = 0.45pt + luma(177)
#let minor-grid = 0.35pt + luma(218)
#let frame-stroke = 0.65pt + luma(42)
#let limit-ink = luma(69)
#let masked = luma(232)

#let trace-stroke(trace, index, colors) = {
  let pattern = if trace.pattern == auto { trace-patterns.at(calc.rem(index, trace-patterns.len())) } else { trace.pattern }
  (thickness: 1.15pt, paint: colors.at(calc.rem(index, colors.len())), dash: dashes.at(pattern), cap: "round")
}

#let valid-point(point) = type(point) == array and point.len() == 2 and point.all(numeric)

// Explicit missing samples and nonpositive log values break strokes at the source.
#let segments(points, valid) = {
  let result = ()
  let current = ()
  for point in points {
    if valid(point) { current.push(point) } else if current.len() > 0 {
      result.push(current)
      current = ()
    }
  }
  if current.len() > 0 { result.push(current) }
  result
}

// Keep masked polygons simple even when a numeric sweep reverses direction.
#let monotonic-parts(points) = {
  if points.len() < 2 { return () }
  let parts = ()
  let current = (points.first(),)
  let direction = 0
  for point in points.slice(1) {
    let previous = current.last()
    let next = if point.first() > previous.first() { 1 } else if point.first() < previous.first() { -1 } else { 0 }
    if next != 0 and direction != 0 and next != direction {
      parts.push(current)
      current = (previous,)
    }
    current.push(point)
    if next != 0 { direction = next }
  }
  if direction != 0 { parts.push(current) }
  parts
}

#let mark(x, y, kind, color, radius: 2.1pt) = {
  if kind == "dense-sites" {
    let r = 0.75pt
    return place(top + left, dx: x - r, dy: y - r, circle(radius: r, fill: color, stroke: none))
  }
  if kind in ("lower-sites", "upper-sites") {
    // The tip touches the bound. Keep the body on the excluded side.
    let tip = if kind == "lower-sites" { 0pt } else { 2.2pt }
    let base = 2.2pt - tip
    return place(top + left, dx: x - 1.3pt, dy: y - tip,
      polygon((1.3pt, tip), (0pt, base), (2.6pt, base), fill: color, stroke: none))
  }
  let size = 2 * radius
  let edge = 0.78pt + color
  place(top + left, dx: x - radius, dy: y - radius, if kind == "square" {
    rect(width: size, height: size, fill: white, stroke: edge)
  } else if kind == "diamond" {
    polygon((radius, 0pt), (size, radius), (radius, size), (0pt, radius), fill: white, stroke: edge)
  } else {
    circle(radius: radius, fill: white, stroke: edge)
  })
}

// Shift off-page coordinates into the curve's local frame before clipping at the plot rectangle.
#let draw-path(points, stroke: none, fill: none) = {
  if points.len() < 2 { return none }
  let dx = calc.min(0pt, ..points.map(point => point.first()))
  let dy = calc.min(0pt, ..points.map(point => point.last()))
  let path = points.map(((x, y)) => (x - dx, y - dy))
  let parts = path.slice(1).map(point => curve.line(point))
  if fill != none { parts.push(curve.close()) }
  place(top + left, dx: dx, dy: dy, curve(curve.move(path.first()), ..parts, stroke: stroke, fill: fill))
}

#let bound-points(value, x, y) = {
  if value == none { return () }
  if numeric(value) {
    assert((y.valid)(value), message: "Limit is outside the numeric range of the y axis.")
    return ((x.from, value), (x.to, value))
  }
  assert(type(value) == array, message: "Plot limit must be a number or a sequence of (x, y) points.")
  let present = value.filter(point => point != none and point.at(1, default: none) != none)
  assert(present.all(point => valid-point(point) and (x.valid)(point.first()) and (y.valid)(point.last())),
    message: "Limit coordinates must be numeric and positive on log axes.")
  value
}

#let axis-value(value) = if numeric(value) { (value,) } else if type(value) == array {
  value.filter(valid-point).map(point => point.last())
} else { () }

#let grid-line(x1, y1, x2, y2, stroke) = place(top + left, dx: x1, dy: y1,
  line(start: (0pt, 0pt), end: (x2 - x1, y2 - y1), stroke: stroke))

#let legend-entry(name, stroke: none, marker: "none", fill: none) = box(baseline: 31%)[
  #box(width: 22pt, height: 9pt)[
    #if marker in site-markers {
      for x in (4pt, 11pt, 18pt) { mark(x, 4.5pt, marker, stroke.paint) }
    } else if fill == none {
      grid-line(0pt, 4.5pt, 22pt, 4.5pt, stroke)
      if marker != "none" { mark(11pt, 4.5pt, marker, stroke.paint) }
    } else { rect(width: 22pt, height: 8pt, fill: fill, stroke: 0.35pt + luma(160)) }
  ]
  #h(3pt)#name
]

#let annotation(callout, x, y, width, height, font-size) = {
  let (px, py) = ((x.position)(callout.point.first()) * width, (1 - (y.position)(callout.point.last())) * height)
  if px < 0pt or px > width or py < 0pt or py > height { return none }
  context {
    let label = text(size: font-size, fill: ink, callout.label)
    let label-width = calc.min(measure(label).width + 6pt, width * 0.55, 108pt)
    let label-box = box(width: label-width, inset: 3pt, fill: white, stroke: 0.45pt + luma(105), label)
    let label-height = measure(label-box).height
    let dx = calc.min(calc.max(px + callout.offset.first(), 0pt), width - label-width)
    let dy = calc.min(calc.max(py + callout.offset.last(), 0pt), calc.max(0pt, height - label-height))
    let edge = if dx < px { dx + label-width } else { dx }
    draw-path(((px, py), (edge, dy + label-height / 2)), stroke: 0.55pt + ink)
    mark(px, py, "circle", ink, radius: 2.5pt)
    place(top + left, dx: dx, dy: dy, label-box)
  }
}

#let scientific-plot(
  traces,
  x: plot-axis(label: "X"), y: plot-axis(label: "Y"),
  lower: none, upper: none, masks: (), shade-limits: true,
  lower-label: "Lower limit", upper-label: "Upper limit", callouts: (),
  width: 420pt, height: 160pt, font-size: 8pt, palette: "mono",
  title: none, caption: none, traceability: none, legend: true,
) = {
  assert(palette in ("mono", "limited"), message: "Plot palette must be mono or limited.")
  assert(width >= 150pt and height >= 50pt, message: "Plot requires at least 150pt width and 50pt height.")
  let colors = if palette == "mono" { (ink,) } else { (rgb("#193858"), rgb("#84382e"), rgb("#285446")) }
  let pad-left = 6.8 * font-size
  let pad-right = 3.5 * font-size
  let pad-top = 1.6 * font-size
  let pad-bottom = 4.1 * font-size
  let w = width - pad-left - pad-right
  let plot-height = height
  assert(w >= 50pt, message: "Increase plot width or reduce the axis font size.")
  let valid(point) = valid-point(point) and valid-axis-value(x, point.first()) and valid-axis-value(y, point.last())
  let points = traces.fold((), (points, trace) => points + trace.points.filter(valid))
  let bound-xs = (lower, upper).filter(value => type(value) == array)
    .map(value => value.filter(valid-point).map(point => point.first())).flatten()
  let xm = resolve-axis(x, points.map(point => point.first()) + bound-xs, int(calc.clamp(w / (8 * font-size), 3, 8)))
  let ym = resolve-axis(y, points.map(point => point.last()) + axis-value(lower) + axis-value(upper), int(calc.clamp(plot-height / (3.5 * font-size), 3, 8)))
  let xy(point) = ((xm.position)(point.first()) * w, (1 - (ym.position)(point.last())) * plot-height)
  let low-stroke = (paint: limit-ink, thickness: 0.8pt, dash: dashes.long-dash)
  let high-stroke = (paint: limit-ink, thickness: 0.8pt, dash: dashes.dash-dot)
  let limits = (
    (parts: segments(bound-points(lower, xm, ym), valid), stroke: low-stroke, label: lower-label, edge: plot-height),
    (parts: segments(bound-points(upper, xm, ym), valid), stroke: high-stroke, label: upper-label, edge: 0pt),
  )
  let labels = ()
  for (i, trace) in traces.enumerate() {
    if trace.name != "" { labels.push(legend-entry(trace.name, stroke: trace-stroke(trace, i, colors), marker: trace.marker)) }
  }
  for band in limits {
    if band.parts.len() > 0 and band.label != "" { labels.push(legend-entry(band.label, stroke: band.stroke)) }
  }
  if masks.len() > 0 or (shade-limits and limits.any(band => band.parts.any(part => part.len() > 1))) {
    labels.push(legend-entry("Out of spec", fill: masked))
  }

  block(width: width, breakable: false)[
    #if title != none { block(below: 4pt, text(size: font-size + 2pt, weight: "semibold", title)) }
    #box(width: width, height: pad-top + plot-height + pad-bottom)[
      #place(top + left, dx: pad-left, dy: pad-top, box(width: w, height: plot-height, clip: true)[
        #for mask in masks {
          let (left, right) = mask.x
          let (bottom, top) = mask.y
          assert((xm.valid)(left) and (xm.valid)(right) and (ym.valid)(bottom) and (ym.valid)(top) and left < right and bottom < top,
            message: "Plot mask requires increasing valid x and y bounds.")
          let (x0, y1) = xy((left, bottom))
          let (x1, y0) = xy((right, top))
          draw-path(((x0, y0), (x1, y0), (x1, y1), (x0, y1)), fill: masked)
        }
        #if shade-limits {
          for band in limits {
            for part in band.parts.fold((), (parts, sequence) => parts + monotonic-parts(sequence)) {
              let coords = part.map(xy)
              draw-path(((coords.first().first(), band.edge), ..coords, (coords.last().first(), band.edge)), fill: masked)
            }
          }
        }
        #for position in xm.minors { grid-line(position * w, 0pt, position * w, plot-height, minor-grid) }
        #for position in ym.minors { grid-line(0pt, (1 - position) * plot-height, w, (1 - position) * plot-height, minor-grid) }
        #for (position, _) in xm.majors { grid-line(position * w, 0pt, position * w, plot-height, major-grid) }
        #for (position, _) in ym.majors { grid-line(0pt, (1 - position) * plot-height, w, (1 - position) * plot-height, major-grid) }
        #for (i, trace) in traces.enumerate() {
          let stroke = trace-stroke(trace, i, colors)
          // Site traces are discrete on the transformed axis, including in the legend.
          if trace.marker in site-markers {
            for point in trace.points.filter(valid) { mark(..xy(point), trace.marker, stroke.paint) }
            continue
          }
          for part in segments(trace.points, valid) {
            let coords = part.map(xy)
            draw-path(coords, stroke: stroke)
            if trace.marker != "none" or coords.len() == 1 {
              for (x, y) in coords { mark(x, y, trace.marker, stroke.paint) }
            }
          }
        }
        #for band in limits {
          for part in band.parts {
            let coords = part.map(xy)
            draw-path(coords, stroke: band.stroke)
            if coords.len() == 1 { mark(..coords.first(), "circle", limit-ink) }
          }
        }
        #for callout in callouts {
          if valid(callout.point) { annotation(callout, xm, ym, w, plot-height, font-size) }
        }
      ])
      #place(top + left, dx: pad-left, dy: pad-top, rect(width: w, height: plot-height, stroke: frame-stroke))
      #for position in xm.minors {
        let px = pad-left + position * w
        grid-line(px, pad-top + plot-height, px, pad-top + plot-height + 2.2pt, frame-stroke)
      }
      #for position in ym.minors {
        let py = pad-top + (1 - position) * plot-height
        grid-line(pad-left - 2.2pt, py, pad-left, py, frame-stroke)
      }
      #for (position, label) in xm.majors {
        let px = pad-left + position * w
        grid-line(px, pad-top + plot-height, px, pad-top + plot-height + 4pt, frame-stroke)
        place(top + left, dx: px - 3.5 * font-size, dy: pad-top + plot-height + 7pt,
          box(width: 7 * font-size, align(center, text(size: font-size, label))))
      }
      #for (position, label) in ym.majors {
        let py = pad-top + (1 - position) * plot-height
        grid-line(pad-left - 4pt, py, pad-left, py, frame-stroke)
        place(top + left, dx: 1.4 * font-size, dy: py - 0.52 * font-size,
          box(width: pad-left - 1.4 * font-size - 7pt, align(right, text(size: font-size, label))))
      }
      #place(top + left, dx: pad-left, dy: pad-top + plot-height + 2.35 * font-size,
        box(width: w, align(center, text(size: font-size + 0.5pt, xm.label))))
      #place(top + left, dx: 0pt, dy: pad-top, box(width: 1.3 * font-size, height: plot-height,
        align(center + horizon, rotate(-90deg, reflow: true, text(size: font-size + 0.5pt, ym.label)))))
    ]
    #if legend and labels.len() > 0 {
      block(above: 3pt, below: 5pt, text(size: font-size, labels.join([ #h(11pt) ])))
    }
    #if caption != none { block(above: 3pt, below: 3pt, text(size: font-size + 0.5pt, caption)) }
    #if traceability != none { block(above: 3pt, text(size: font-size - 0.5pt, fill: luma(75), traceability)) }
  ]
}
