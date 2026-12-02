#import "lib/scientific-plot.typ": plot-axis, plot-trace, scientific-plot

#set page(paper: "a4", margin: 22mm)
#set text(size: 10pt)

#let figure = json("waveform.json")
#let to-point(p) = (p.at("x", default: none), p.at("y", default: none))
#let limits(key) = {
  let values = figure.at(key, default: none)
  if values == none { return none }
  values.map(value => {
    let point = to-point(value)
    if point.first() == none or point.last() == none or (figure.logX and point.first() <= 0) { none }
    else { point }
  })
}
#let traces = figure.traces.map(trace => plot-trace(trace.points.map(to-point), name: trace.label,
  marker: if trace.points.len() <= 25 { "circle" } else { "none" }))
#let basis = figure.at("basis", default: "")

= Waveform inspection
#figure.title
#v(6pt)
#scientific-plot(traces,
  x: plot-axis(label: figure.xLabel, unit: figure.at("xUnit", default: ""), scale: if figure.logX { "log" } else { "linear" }),
  y: plot-axis(label: "Value", unit: figure.at("yUnit", default: "")),
  lower: limits("lower"), upper: limits("upper"), shade-limits: figure.shadeLimits,
  width: 450pt, height: 185pt,
  caption: if basis != "" [Coordinate basis: #basis],
)

#block(above: 8pt, text(size: 8pt)[
  #for trace in figure.traces [
    #strong(trace.label) · #trace.source
    #linebreak()
  ]
  This figure is for waveform inspection. The run record contains the evaluated result.
])
