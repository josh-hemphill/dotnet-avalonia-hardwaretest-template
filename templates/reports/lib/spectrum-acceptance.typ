#import "sample-chart.typ": report-number

#let spectrum-acceptance(run) = {
  let results = run.at("spectrumEnvelopeResults", default: ())
  if results.len() > 0 [
    == Spectrum acceptance
    #for result in results [
      *#result.metricKey (#result.unit)* · #result.envelopeId revision #result.revision · #result.verdict
      #let resolved = result.at("resolvedFrequency", default: none)
      #if resolved != none [
        #let authored = run.at("spectrumEnvelopes", default: ()).find(use =>
          use.envelope.id == result.envelopeId and use.envelope.revision == result.revision)
        #let binding = if authored == none { none } else { authored.envelope.at("frequencyBinding", default: none) }
        #if binding != none [
          #linebreak() Input #binding.key · #report-number(resolved.inputValue) #binding.unit
        ]
        #linebreak() Resolved reference #report-number(resolved.referenceHz) Hz
        #let proportional = resolved.at("mode", default: "offset") == "proportional"
        #if proportional and binding != none [
          #linebreak() Proportional scaling · authored anchor #report-number(binding.anchorHz) Hz
        ]
        #let multiplier = if binding == none { 1 } else { binding.at("referenceMultiplier", default: 1) }
        #if multiplier != 1 [
          #linebreak() Applied reference multiplier #report-number(multiplier) · anchor #report-number(resolved.referenceHz * multiplier) Hz
        ]
        #let producer = resolved.at("sourceStepRunId", default: none)
        #if producer != none [
          #linebreak() Source execution #producer
          #let iteration = resolved.at("sourceIterationIndex", default: none)
          #if iteration != none [ · iteration #iteration ]
        ]
        #for band in resolved.bands [
          #linebreak() #band.name · #report-number(band.startHz)–#report-number(band.endHz) Hz#if proportional [ · maximum gap #report-number(band.maximumGapHz) Hz ]
        ]
        #linebreak()
      ]
      #if result.bands.len() == 0 [#result.detail]
      #for band in result.bands [
        - #band.detail
      ]
    ]
  ]
}
