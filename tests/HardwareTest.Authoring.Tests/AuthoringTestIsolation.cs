using Xunit;

// Authoring tests share OpenTAP's process-global plugin/settings caches and
// mutate plugin-search roots. Serialize independent test cases as in the UI
// suite. Explicit task/barrier concurrency inside a test remains exercised.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
