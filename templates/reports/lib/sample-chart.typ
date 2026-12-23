// Offline sample chart helpers for HardwareTest reports (no @preview packages).
#import "plot/axes.typ": numeric
#import "scientific-plot.typ": scientific-plot, plot-trace
//
// Parse run.json then chart a series:
//   #let run = json("run.json")
//   #line-chart(samples-for(run, "VDC"), title: "VDC")
// Pin to a step:
//   #line-chart(samples-for(run, "VDC", step-path: "Sample Hardware Suite/Acquire VDC"), title: "Acquire VDC")

#import "plot/capture-projection.typ" as projection
#let sample-rows = projection.sample-rows
#let sample-field = projection.sample-field

#let samples-for(run, channel, step-path: none) = {
  let rows = sample-rows(run)
  let filtered = rows.filter(s => {
    let ch = str(sample-field(s, "channel", "Channel"))
    if lower(ch) != lower(channel) {
      return false
    }
    if step-path == none {
      return true
    }
    return str(sample-field(s, "stepPath", "StepPath")) == step-path
  })
  filtered.enumerate().map(((i, s)) => {
    let value = sample-field(s, "value", "Value")
    (i, if value in (none, "", "NaN", "Infinity", "-Infinity") { none } else { float(value) })
  })
}

#let channel-names(run, max-count: 4) = {
  let rows = sample-rows(run)
  if rows.len() == 0 {
    return ()
  }
  let seen = ()
  for s in rows {
    let ch = str(sample-field(s, "channel", "Channel"))
    if ch != "" and ch not in seen {
      seen.push(ch)
    }
    if seen.len() >= max-count {
      break
    }
  }
  seen
}

#let plotted-series(run, max-count: 4, typed-cap: 0) = {
  let plots = projection.capture-groups(run)
  if max-count != auto {
    if typed-cap > 0 {
      let typed(group) = str(group.basis).starts-with("InstrumentComponents ")
      let legacy = plots.filter(group => not typed(group))
      let instruments = plots.filter(typed)
      plots = legacy.slice(0, calc.min(max-count, legacy.len())) + instruments.slice(0, calc.min(typed-cap, instruments.len()))
    } else { plots = plots.slice(0, calc.min(max-count, plots.len())) }
  }
  plots.map(projection.project-plot)
}

// Existing templates can still call the simple helper. The first value is numeric X.
#let line-chart(points, title: "", width: 420pt, height: 150pt) = {
  if points.len() == 0 { return none }
  scientific-plot((plot-trace(points),), title: if title == "" { none } else { title }, width: width, height: height)
}

// Keep large and small values compact in numeric cells. Run evidence keeps full precision.
#let report-number(value) = {
  if not numeric(value) { return "—" }
  if value == 0 { return "0" }
  let magnitude = int(calc.floor(calc.log(calc.abs(value), base: 10)))
  if magnitude >= 5 or magnitude < -4 {
    let exponent = calc.clamp(magnitude, -307, 307)
    let coefficient = value / calc.pow(10.0, exponent)
    str(calc.round(coefficient, digits: 5)) + "e" + str(exponent)
  } else {
    str(calc.round(value, digits: calc.max(0, 7 - magnitude)))
  }
}

// Use the same rows as Results. Skips remain visible but have their own count.
#let verdict-rows(run) = run.at("samples", default: ()).filter(row => {
  let verdict = row.at("rowVerdict", default: none)
  verdict != none and verdict.trim() != ""
})

#let observation-summary(run) = {
  let rows = verdict-rows(run)
  let skipped = rows.filter(projection.skipped).len()
  if skipped > 0 {
    let evaluated = rows.len() - skipped
    block(stroke: 0.6pt, inset: 7pt, width: 100%)[
      *#evaluated evaluated rows / #skipped steps marked N/A (Skipped)*
    ]
  }
}

// Evaluated rows carry their own producer timestamps and verdicts.
#let evaluated-results(run) = {
  let rows = verdict-rows(run)
  if rows.len() > 0 [
    == Evaluated results
    #text(size: 8pt, table(
      columns: (2.5fr, 1fr, 1fr, 1fr, 0.65fr, 0.75fr, 1.5fr),
      inset: 4pt,
      table.header([Result], [Value], [Low], [High], [Unit], [Verdict], [Timestamp (UTC)]),
      ..rows.map(row => {
        let skipped = projection.skipped(row)
        let number(key) = if skipped { "—" } else { report-number(row.at(key, default: none)) }
        let timestamp = row.at("timestamp", default: "").split("T")
        let time = timestamp.at(1, default: "").trim("+00:00", at: end)
        (
          {
            let key = row.at("metricKey", default: row.at("channel", default: "")).replace(".", ".\u{200b}")
            let label = row.at("metricDisplayName", default: none)
            if label == none or label == "" { key } else [#label #linebreak() #key]
          },
          number("value"),
          number("limitLow"),
          number("limitHigh"),
          if skipped { "—" } else { row.at("unit", default: "") },
          if skipped { "Skipped" } else { row.at("rowVerdict") },
          [#timestamp.at(0) #linebreak() #time],
          ..if skipped {
            let reason = row.at("skipReason", default: "")
            let path = row.at("stepPath", default: "")
            let execution = row.at("stepRunId", default: "")
            (table.cell(colspan: 7)[
              *N/A (Skipped)* · #if reason == "" [Reason not supplied] else { reason }
              #if path != "" or execution != "" [#linebreak() #path · #execution]
            ],)
          } else { () },
        )
      }).flatten(),
    ))
    #let events = run.at("events", default: ())
    #let provenance = events.filter(event => event.at("name", default: "") in ("procedure.source", "tables"))
    #let routes = events.filter(event => event.at("name", default: "") == "case.route")
    #if provenance.len() > 0 or routes.len() > 0 [
      == Procedure and capture provenance
      #for event in provenance [
        #text(size: 8pt, event.at("label", default: "")) #linebreak()
      ]
      // Count each capture once instead of rescanning the whole run for each route.
      #let captures = (:)
      #for point in run.at("samples", default: ()) {
        if not projection.skipped(point) and point.at("sampleIndex", default: none) != none {
          let key = repr(point.at("stepRunId", default: ""))
          captures.insert(key, captures.at(key, default: 0) + 1)
        }
      }
      #for event in routes {
        let execution = event.at("stepRunId", default: none)
        let sample = rows.find(row => row.at("stepRunId", default: "") == execution)
        if sample != none {
          let path = event.at("stepPath", default: "")
          let attempts = routes.filter(other => other.at("producerStepId", default: "") == event.at("producerStepId", default: none))
          let attempt = attempts.position(other => other.at("stepRunId", default: "") == execution)
          let config = events.find(mark => mark.at("name", default: "") == "case.configuration" and mark.at("stepRunId", default: "") == execution)
          let linked = rows.filter(row => row.at("stepRunId", default: "") == execution).map(row => row.at("metricKey", default: "")).join(", ")
          let count = captures.at(repr(execution), default: 0)
          text(size: 8pt, [
            *#path* · Attempt #(if attempt == none { 1 } else { attempt + 1 })
            #if config != none [ · #config.at("label", default: "")]
            #linebreak()
            #event.at("label", default: "") #linebreak()
            Execution #execution · #count capture points #linebreak()
            #linked.replace(".", ".\u{200b}")
          ])
          parbreak()
        }
      }
    ]
  ]
}


#let instrument-results(run) = {
  let rows = sample-rows(run).filter(row => row.at("instrumentResult", default: none) != none)
  if rows.len() > 0 [
    == Instrument result publications
    #if rows.any(row => row.instrumentResult.parameters.at("HardwareTestSimulation", default: "False") == "True") [
      *Simulation evidence.* Publications marked simulated use scripted interactions or synthetic data.
    ]
    #text(size: 8pt, table(
      columns: (2fr, 1.3fr, 1fr, 1.8fr), inset: 4pt,
      table.header([Operation], [Value or representation], [Status], [Publication ID]),
      ..rows.map(row => {
        let meta = row.instrumentResult
        let parameters = meta.parameters
        let status = row.at("instrumentStatus", default: none)
        let unit = row.at("unit", default: none)
        let value = if status == "Overload" { "—" }
          else if row.at("isCapture", default: false) {
            parameters.at("Representation", default: "Unreported") + if unit in (none, "") { "" } else { " (" + unit + ")" }
          }
          else if meta.table == "InstrumentComponents.Boolean.v1" { if row.at("instrumentBoolean", default: false) { "True" } else { "False" } }
          else if meta.table == "InstrumentComponents.Count.v1" { str(row.at("instrumentCount", default: int(row.value))) }
          else { report-number(row.value) + if unit == none { "" } else { " " + unit } }
        let suffix = if parameters.at("HardwareTestSimulation", default: "False") == "True" { " (simulated)" } else { "" }
        let operation = parameters.at("Operation", default: "") + suffix
        (operation, value, if status == none { "—" } else { status },
          meta.publicationId.replace("-", "-\u{200b}"))
      }).flatten(),
    ))
    The run record and publication CSV retain requested arguments and host-declared commissioning.
    Amplitude programming reports an observed setting. Acquisition intervals describe bounds within each bin.
  ]
}
