#import "lib/sample-chart.typ": evaluated-results, instrument-results, observation-summary
#import "lib/plot/report-plots.typ": report-plots
#import "lib/spectrum-acceptance.typ": spectrum-acceptance

= Test Report
#v(0.5em)
#text(size: 14pt)[#sys.inputs.title]

#line(length: 100%)

#if sys.inputs.at("simulation", default: "") != "" [
  *SIMULATION — diagnostic evidence*
  #linebreak()
  #sys.inputs.simulation
]

== Summary
- *Run ID:* #sys.inputs.runId
- *Plan / Suite:* #sys.inputs.planName
- *Plan SHA-256:* #sys.inputs.planSha256
- *Program metadata SHA-256:* #sys.inputs.programSidecarSha256
- *Execution scope:* #sys.inputs.executionScope
- *DUT Serial:* #sys.inputs.dutSerial
- *Result:* #sys.inputs.result
- *Started:* #sys.inputs.startedAt
- *Completed:* #sys.inputs.completedAt
- *Sample count:* #sys.inputs.sampleCount
- *Software:* #sys.inputs.appVersion (#sys.inputs.appCommit)

#observation-summary(json("run.json"))

== Notes
#sys.inputs.notes

#if sys.inputs.measurementOutcomes != "" [
  == Measurement validity
  #sys.inputs.measurementOutcomes
]

#if sys.inputs.at("timedWaits", default: "") != "" [
  == Timed waits
  #sys.inputs.timedWaits
]

#if sys.inputs.executionScopeKind == "diagnostic-selection" [
  #text(fill: orange)[*DIAGNOSTIC SELECTION ONLY*]
  This run cannot certify production acceptance.
] else if sys.inputs.executionScopeKind == "reference-acquisition" [
  #text(fill: orange)[*REFERENCE ACQUISITION ONLY*]
  Dependent reference acceptance was not evaluated. This is not production acceptance.
] else if sys.inputs.at("stationHealthVariance", default: "") == "pending" [
  *EXPIRED STATION HEALTH — engineering variance review pending*
] else if sys.inputs.result == "Skipped" [
  #text(fill: orange)[*SKIPPED*]
] else if sys.inputs.result == "Passed" [
  #text(fill: green)[*PASS*]
] else [
  #text(fill: red)[*FAIL*]
]

#if sys.inputs.includeReferenceEvidence == "true" [
  == Bench reference evidence
  #sys.inputs.referenceEvidence
]

#if sys.inputs.attestationDetail != "" [
  == Badge attestation
  - *Party:* #sys.inputs.attestationDetail
  - *Presentation:* #sys.inputs.attestationKind
  #if sys.inputs.attestationAt != "" [
    - *At:* #sys.inputs.attestationAt
  ]
]
#sys.inputs.proofInstructions

#if sys.inputs.includeHistory == "true" [
  == DUT history
  - *Severity:* #sys.inputs.historySeverity
  - #sys.inputs.historySummary
  #if sys.inputs.historyMetrics != "" [
    #sys.inputs.historyMetrics
  ]
]

#evaluated-results(json("run.json"))
#instrument-results(json("run.json"))
#spectrum-acceptance(json("run.json"))

#report-plots(json("run.json"))

#if sys.inputs.attemptSummary != "" [
  == Step attempts
  #sys.inputs.attemptSummary
]
