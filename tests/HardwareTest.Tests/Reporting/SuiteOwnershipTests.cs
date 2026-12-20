using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class SuiteOwnershipTests
{
    private static TestRunRecord Run(string id, bool diagnostic) => new()
    {
        RunId = id,
        PlanName = "Probe " + id,
        Result = RunResult.Passed,
        ExecutionScope = diagnostic ? RunExecutionScopes.DiagnosticSelection : null,
    };

    private static SuiteRunRecord Suite(string id, params TestRunRecord[] members) => new()
    {
        SuiteRunId = id,
        SuiteName = "Batch " + id,
        Result = RunResult.Passed,
        PlanRuns = [.. members],
    };

    private static Dictionary<string, byte[]> Snapshot(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

    private static void AssertUnchanged(string root, Dictionary<string, byte[]> before)
    {
        var after = Snapshot(root);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task A_saved_member_cannot_become_another_aggregate(bool diagnostic, bool backup, bool? supplyStore)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch", Run("probe", diagnostic));
        await suites.SaveAsync(original);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (backup) File.Move(path, path + ".bak");
        var member = Path.Combine(runs.GetRunDirectory("probe"), "run.json");
        if (backup) File.Move(member, member + ".bak");

        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, supplyStore is true ? suites : null);
        var rejected = Suite("probe", Run("new-child", diagnostic));
        var before = Snapshot(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            supplyStore is null ? suites.SaveAsync(rejected) : reports.GenerateSuitePdfAsync(rejected));
        AssertUnchanged(temp.RunsDirectory, before);
        Assert.Null(rejected.ReportPdfPath);

        var reopened = (await suites.LoadAsync("batch"))!;
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(reopened)));
        Assert.Equal("Probe probe", (await runs.LoadAsync("probe"))!.PlanName);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task A_published_aggregate_cannot_become_a_member(bool diagnostic, bool supplyStore)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, supplyStore ? suites : null);
        var original = Suite("probe", Run("child", diagnostic));
        var pdf = await reports.GenerateSuitePdfAsync(original);
        var before = Snapshot(temp.RunsDirectory);
        var rejected = Suite("second", Run("new-child", false), Run("probe", diagnostic));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(rejected));
        AssertUnchanged(temp.RunsDirectory, before);

        var replacement = await reports.GenerateSuitePdfAsync(original);
        Assert.NotEqual(pdf, replacement);
        Assert.True(File.Exists(replacement));
        Assert.Equal(supplyStore, await suites.LoadAsync("probe") is not null);
    }

    [Theory]
    [InlineData("PROBE", false, true)]
    [InlineData("PROBE", true, false)]
    [InlineData("probe.", false, false)]
    [InlineData("probe .", true, true)]
    public async Task A_single_run_cannot_introduce_a_member_alias(string alias, bool backup, bool diagnostic)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch", Run("probe", diagnostic));
        await suites.SaveAsync(original);
        var path = Path.Combine(runs.GetRunDirectory("probe"), "run.json");
        if (backup) File.Move(path, path + ".bak");
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var before = Snapshot(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => runs.SaveAsync(Run(alias, !diagnostic)));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.GeneratePdfAsync(Run(alias, diagnostic)));
        AssertUnchanged(temp.RunsDirectory, before);
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(original)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Only_suite_publication_can_create_the_first_aggregate(bool diagnostic, bool backup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch", Run("probe", diagnostic));
        await suites.SaveAsync(original);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (backup) File.Move(path, path + ".bak");
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, backup ? suites : null);
        var before = Snapshot(temp.RunsDirectory);
        var unrelated = Run("batch", diagnostic);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(unrelated));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(unrelated));
        AssertUnchanged(temp.RunsDirectory, before);

        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(original)));
        var aggregate = (await runs.LoadAsync("batch"))!;
        if (backup)
        {
            path = Path.Combine(runs.GetRunDirectory("batch"), "run.json");
            File.Move(path, path + ".bak");
        }
        await runs.SaveAsync(aggregate);
        Assert.True(File.Exists(await reports.GeneratePdfAsync(aggregate)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embedded_members_keep_their_reservations_after_run_retention(bool backup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch", Run("probe?", true));
        await suites.SaveAsync(original);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (backup) File.Move(path, path + ".bak");
        Directory.Delete(runs.GetRunDirectory("probe?"), true);
        var reopened = new FileRunStore(temp.RunsDirectory);
        var reopenedSuites = new FileSuiteRunStore(reopened, temp.RunsDirectory);
        var before = Snapshot(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopenedSuites.SaveAsync(Suite("probe?", Run("new-child", true))));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopenedSuites.SaveAsync(Suite("PROBE*.", Run("new-child", true))));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopened.SaveAsync(Run("PROBE*.", false)));
        AssertUnchanged(temp.RunsDirectory, before);
        await reopenedSuites.SaveAsync(original);
        Assert.True((await reopened.LoadAsync("probe?"))!.IsDiagnosticSelection);
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("BATCH.")]
    [InlineData("PROBE")]
    public async Task Direct_writes_wait_for_the_aggregate_and_member_reservations(string competingId)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = Suite("batch", Run("probe", false));
        var publication = suites.PublishReportAsync(original, runs, async _ =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(timeout.Token);
            return "working.pdf";
        }, persistSuite: true, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var competing = runs.SaveAsync(Run(competingId, false), timeout.Token);
        var queued = !competing.IsCompleted;
        resume.SetResult();
        Assert.Equal("working.pdf", await publication.WaitAsync(timeout.Token));
        var failure = await Record.ExceptionAsync(() => competing);
        if (competingId == "batch") _ = Assert.IsType<InvalidOperationException>(failure);
        else _ = Assert.IsType<InvalidDataException>(failure);
        Assert.True(queued);
        Assert.Null(await runs.LoadAsync("batch"));
        Assert.Equal("Probe probe", (await runs.LoadAsync("probe"))!.PlanName);
    }

    [Fact]
    public async Task An_existing_standalone_report_cannot_be_taken_over_by_a_new_suite()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        var original = Run("standalone", false);
        var first = await reports.GeneratePdfAsync(original);
        var before = Snapshot(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            reports.GenerateSuitePdfAsync(Suite("standalone", Run("new-child", false))));
        AssertUnchanged(temp.RunsDirectory, before);
        Assert.NotEqual(first, await reports.GeneratePdfAsync(original));
    }

    [Fact]
    public async Task An_implicit_v5_aggregate_keeps_its_identity_through_standalone_edits_and_regeneration()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        var original = Suite("batch", Run("probe", false));
        var legacy = Run("batch", false);
        legacy.SchemaVersion = 5;
        legacy.SuiteHealthVariances = [];
        await runs.SaveAsync(legacy);
        _ = await reports.GenerateSuitePdfAsync(original);
        var aggregate = (await runs.LoadAsync("batch"))!;
        aggregate.OperatorName = "A. Operator";
        await runs.SaveAsync(aggregate);
        _ = await reports.GeneratePdfAsync(aggregate);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Run("batch", false)));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(Suite("second", Run("batch", false))));
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(original)));
        Assert.Equal(5, (await runs.LoadAsync("batch"))!.SchemaVersion);
        Assert.Null(await suites.LoadAsync("batch"));
    }

    [Fact]
    public async Task Only_recoverable_members_are_reserved_and_replacements_refresh_membership()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch", Run("probe", false));
        await suites.SaveAsync(original);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        var damaged = Path.Combine(suites.GetSuiteRunDirectory("unrelated"), "suite-run.json");
        await File.WriteAllTextAsync(damaged, "{invalid");
        await runs.SaveAsync(Run("unrelated-run", false));
        original.PlanRuns.Add(Run("added", true));
        await suites.SaveAsync(original);
        Directory.Delete(runs.GetRunDirectory("added"), true);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => runs.SaveAsync(Run("ADDED", false)));
        File.Move(path, path + ".bak", overwrite: true);
        await File.WriteAllTextAsync(path, "{corrupt");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(Suite("added", Run("last", true))));
        Assert.Equal("{corrupt", await File.ReadAllTextAsync(path));
        Assert.Equal("{invalid", await File.ReadAllTextAsync(damaged));
        Assert.Equal(2, (await suites.LoadAsync("batch"))!.PlanRuns.Count);
    }

    [Theory]
    [InlineData(5, false, false, false)]
    [InlineData(6, false, false, true)]
    [InlineData(6, true, false, false)]
    [InlineData(6, true, false, true)]
    [InlineData(5, false, true, false)]
    [InlineData(6, false, true, true)]
    [InlineData(6, true, true, false)]
    [InlineData(6, true, true, true)]
    public async Task Direct_saves_cannot_convert_a_member_to_an_aggregate(int schema, bool diagnostic,
        bool retainedOnly, bool backup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var member = Run("probe", diagnostic);
        member.SchemaVersion = schema;
        var original = Suite("batch", member);
        await suites.SaveAsync(original);
        var changed = (await runs.LoadAsync("probe"))!;
        if (retainedOnly) Directory.Delete(runs.GetRunDirectory("probe"), true);
        if (backup)
        {
            var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
            File.Move(path, path + ".bak");
        }
        var before = Snapshot(temp.RunsDirectory);
        changed.SuiteHealthVariances = [];
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(changed));
        AssertUnchanged(temp.RunsDirectory, before);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync((await suites.LoadAsync("batch"))!)));
        var saved = (await runs.LoadAsync("probe"))!;
        Assert.Null(saved.SuiteHealthVariances);
        Assert.Equal(schema, saved.SchemaVersion);
        Assert.Equal(diagnostic, saved.IsDiagnosticSelection);
    }

    [Theory]
    [InlineData("{\"schemaVersion\":\"bad\",\"planRuns\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"planRuns\":[],\"result\":{}}")]
    public async Task Restorable_backup_reserves_members_even_when_the_primary_projects_empty(string damaged)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await suites.SaveAsync(Suite("batch", Run("probe", true)));
        Directory.Delete(runs.GetRunDirectory("probe"), true);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        File.Move(path, path + ".bak");
        await File.WriteAllTextAsync(path, damaged);
        var before = Snapshot(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Run("probe", false)));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => runs.SaveAsync(Run("PROBE", false)));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(Suite("probe", Run("new", true))));
        AssertUnchanged(temp.RunsDirectory, before);
        var recovered = (await suites.LoadAsync("batch"))!;
        Assert.True(Assert.Single(recovered.PlanRuns).IsDiagnosticSelection);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(recovered)));
    }
}
