#import "capture-projection.typ": capture-groups, drawable, frequency-axis, project-plot
#import "stored-capture.typ": stored-plot
#import "spectrum-capture.typ" as spectrum-plot

#let capture-label(plot) = {
  let execution = if plot.attempt == "" { "segment " + str(plot.chunk + 1) } else { "execution " + plot.attempt }
  let identity = if plot.capture-id == "" { execution } else { "capture " + plot.capture-id + ", " + execution }
  plot.metric + (if plot.step == "" { "" } else { " · " + plot.step }) + " (" + identity + ")"
}

#let report-plots(run) = {
  let enabled = sys.inputs.at("plotSectionEnabled", default: sys.inputs.at("includePlots", default: "false")) == "true"
  if not enabled { return [== Plots
    Plot section disabled.] }

  let groups = capture-groups(run, include-incomplete: true)
  let all = groups.filter(drawable)
  let unavailable = groups.filter(group => not drawable(group))
  if groups.len() == 0 { return [== Plots
    The run has no plottable series.] }

  let cap = calc.clamp(int(sys.inputs.at("typedPlotCap", default: "4")), 0, 64)
  if sys.inputs.at("prioritizeAcceptancePlots", default: "false") == "true" {
    let accepted(plot) = spectrum-plot.spectrum-selection(run, plot) != none
    all = all.filter(accepted) + all.filter(plot => not accepted(plot))
  }
  let count = calc.min(cap, all.len())
  let series = all.slice(0, count)
  let omitted = all.slice(count)
  let log = sys.inputs.at("logFrequencyPlots", default: "false") == "true"
  [
    == Plots
    #if all.len() == 0 [No eligible waveforms to plot.] else [Rendered #series.len() of #all.len() eligible plots.]
    #if unavailable.len() > 0 [
      #unavailable.len() series unavailable because recorded points or coordinates are incomplete.
      #for plot in unavailable [#linebreak() #text(size: 8pt, capture-label(plot))]
    ]
    #if omitted.len() > 0 [
      #omitted.len() omitted by the plot cap.
      #for plot in omitted [#linebreak() #text(size: 8pt, capture-label(plot))]
    ]
    #for plot in series [
      #let label = if plot.unit == none or plot.unit == "" { plot.metric } else { plot.metric + " (" + plot.unit + ")" }
      #let caption = if plot.step == none or plot.step == "" { label } else { label + " · " + plot.step }
      #let capture = project-plot(plot)
      #figure(if (log and frequency-axis(capture.coordinate-unit, basis: capture.basis)) or spectrum-plot.has-envelope(run, plot) {
        spectrum-plot.stored-plot(run, capture, log-frequency: log)
      } else { stored-plot(run, capture) }, caption: caption)
      #v(0.5em)
    ]
  ]
}
