# OpenTAP execution resource limits

The host admits only the final enabled step selection. Before opening or dispatching
hardware, it expands nested Basic repeat loops with saturating arithmetic and rejects
plans whose declared ordinary work exceeds the station-owned operation, result,
estimated-byte, or scheduled-dwell budget.

Bundled Basic steps accept these plan values:

- sample and bit counts: 1 through 10,000;
- intervals: 0 through 60,000 milliseconds;
- one acquisition's scheduled dwell: at most 600,000 milliseconds;
- Basic repeat counts: 1 through 1,000.

The default run budget is 100,000 ordinary logical hardware operations, 1,024
safety-cleanup operations, 100,000 retained rows, 64 MiB of estimated retained data,
30 minutes of planned dwell, and one hour of elapsed execution. `ExecutionResourceLimits` is host-owned and may be
lowered by a deployment or focused test; a TapPlan cannot raise it.

## Hardware-operation meter

The preflight and runtime meter use the same cost contract. Identity costs one query.
Acquire Voltage costs one configuration plus its sample reads. Mean GTE costs one
operation per read. Instrument-backed Bit Sweep costs one configuration plus its bit
reads. A direct registered-device operation is charged at the journal immediately
before dispatch. A registered composite reserves its validated dispatch upper bound
before beginning; physical runs refuse unclassified steps without an explicit IExecutionResourceCost bound. Built-in serial groups, repeats and known software steps retain their normal behavior. Only approved plugins may declare costs, including zero for software-only work.

Safe shutdown is not charged to the ordinary-work meter. It remains a separate,
finite cleanup path so exhaustion cannot consume the authority needed to issue the
bounded output-off and reset sequence. If ordinary work or the execution deadline
is exhausted, the host pre-reserves and invokes each enabled, explicitly bounded
cleanup step that has not already started exactly once before releasing run
ownership. Plan-defined cleanup without a trusted bound is refused during preflight.

## Runtime exhaustion

The host atomically latches the first exhausted resource, stops ordinary work, and
returns an Error summary whose message starts with `Execution resource limit
exceeded`. Caller cancellation remains a Cancelled result and is not relabeled as
resource exhaustion.

One shared `ResultRetentionBudget` meters result tables, step records, and journal
diagnostics before materializing them. Once its row or byte ceiling is reached, later
ordinary publications are discarded and the run is stopped; the already retained
evidence and the bounded terminal diagnostic remain available for the summary.
