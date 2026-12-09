#import "lib/fixture/ladder.typ": ladder-figure

#set page(margin: 0.8in)
#set text(size: 11pt)

#let run = json("run.json")

= Differential ladder evidence

*Procedure:* #run.planName *Run ID:* #run.runId *Run result:* #run.result

#ladder-figure(run)
