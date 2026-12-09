// Preserve the public two-argument helper and expose the optional frequency hint.
#import "spectrum-capture.typ" as capture-plot

#let stored-plot(run, capture, log-frequency: false) = capture-plot.stored-plot(run, capture, log-frequency: log-frequency)
