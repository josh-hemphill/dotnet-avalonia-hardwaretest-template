#set page(margin: 1in)
#set text(size: 11pt)
#let run = json("run.json")
#let session = run.at("sessionFields", default: (:))
= Job Order Report

*Job order number:* #session.at("jobOrderNumber", default: "Unavailable")

*Procedure:* #run.planName

*DUT serial:* #run.at("dutSerial", default: "Unavailable")

*Result:* #sys.inputs.result

*Run ID:* #run.runId
