#let spectrum-acceptance(run) = {
  let results = run.at("spectrumEnvelopeResults", default: ())
  if results.len() > 0 [
    == Spectrum acceptance
    #for result in results [
      *#result.metricKey (#result.unit)* · #result.envelopeId revision #result.revision · #result.verdict
      #if result.bands.len() == 0 [#result.detail]
      #for band in result.bands [
        - #band.detail
      ]
    ]
  ]
}
