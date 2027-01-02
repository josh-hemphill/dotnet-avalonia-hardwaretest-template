// Preserve existing positional calls and pass through the optional presentation settings.
#import "spectrum-capture.typ" as capture-plot

#let stored-plot(run, capture, log-frequency: false, y-label: "Value", show-verdict: false) = {
  capture-plot.stored-plot(run, capture, log-frequency: log-frequency, y-label: y-label, show-verdict: show-verdict)
}
