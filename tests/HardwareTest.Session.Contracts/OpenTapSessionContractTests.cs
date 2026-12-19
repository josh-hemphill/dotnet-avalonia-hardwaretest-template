using System.Reflection;
using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Session.Contracts;

/// Behavioral contract for <see cref="IOpenTapSession"/> — assert against both real and fake.
public abstract class OpenTapSessionContractTests
{
    protected abstract Task<IOpenTapSession> CreateUnloadedSessionAsync();

    protected abstract Task<IOpenTapSession> CreateLoadedSessionAsync(ContractPlan plan);

    [Fact]
    public async Task Unloaded_reports_empty_initial_state()
    {
        var session = await CreateUnloadedSessionAsync();
        Assert.True(string.IsNullOrEmpty(session.LoadedPlanName));
        Assert.True(string.IsNullOrEmpty(session.LoadedPlanPath));
        Assert.Null(session.LoadedProgramArtifactIdentity);
        Assert.Null(session.LoadedPlanSha256);
        Assert.Null(session.LoadedProgramSidecarSha256);
        Assert.Empty(session.StepTree);
        Assert.False(session.IsAwaitingOperator);
        Assert.Null(session.PendingInteraction);
    }

    [Theory]
    [MemberData(nameof(AllPlans))]
    public async Task Load_sets_plan_identity_unique_paths_and_safe_shutdown(ContractPlan plan)
    {
        var session = await CreateLoadedSessionAsync(plan);
        Assert.False(string.IsNullOrWhiteSpace(session.LoadedPlanName));
        Assert.False(string.IsNullOrWhiteSpace(session.LoadedPlanPath));
        Assert.Null(session.LoadedProgramArtifactIdentity);
        Assert.NotEmpty(session.StepTree);

        var paths = Flatten(session.StepTree).Select(n => n.Path).ToList();
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(
            Flatten(session.StepTree),
            n => n.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Run_progress_is_monotonic_and_reaches_terminal_verdict()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.Simple);
        await ApplyDefaultStationAsync(session);

        var percents = new List<double>();
        // Progress<T> posts to the sync context / thread pool and can reorder frames under
        // parallel xUnit load; invoke handlers inline so monotonicity is meaningful.
        var progress = new SyncProgress<OpenTapProgress>(p => percents.Add(p.OverallPercent));
        var summary = await session.RunAsync(progress);

        Assert.NotEmpty(percents);
        for (var i = 1; i < percents.Count; i++)
        {
            Assert.True(
                percents[i] + 0.001 >= percents[i - 1],
                $"Progress decreased: {percents[i - 1]} → {percents[i]}");
        }

        Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");
        Assert.Contains(percents, p => p >= 100 || Math.Abs(p - 100) < 0.001);
    }

    [Fact]
    public async Task Pause_blocks_until_resume_then_run_completes()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.WithLoop);
        await ApplyDefaultStationAsync(session);

        // Pause before Run so short sweep demos cannot finish before the pause lands.
        session.Pause();
        var completed = new TaskCompletionSource<OpenTapRunSummary>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = session.RunAsync().ContinueWith(
            t =>
            {
                _ = t.IsCompletedSuccessfully
                    ? completed.TrySetResult(t.Result)
                    : t.IsFaulted ? completed.TrySetException(t.Exception.InnerExceptions) : completed.TrySetCanceled();
            },
            TaskScheduler.Default);

        var stillRunning = await Task.WhenAny(completed.Task, Task.Delay(150)) != completed.Task;
        Assert.True(stillRunning, "Run completed while paused.");

        session.Resume();
        var finished = await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(30))) == completed.Task;
        Assert.True(finished, "Run did not complete after Resume.");
        var summary = await completed.Task;
        Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");
        await runTask;
    }

    [Fact]
    public async Task Abort_reaches_terminal_state_and_second_abort_is_noop()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.WithInteraction);
        await ApplyDefaultStationAsync(session);

        var runTask = session.RunAsync();
        _ = Task.Run(async () =>
        {
            await Task.Delay(40);
            if (session.IsAwaitingOperator)
            {
                session.Resume(session.PendingInteraction is { } pending
                    ? OperatorInteractionResponse.Continue(pending.Id)
                    : null);
            }

            await Task.Delay(30);
            session.Abort(safetyStop: true);
            session.Abort(safetyStop: true);
        });

        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");
        Assert.Equal(RunResult.Cancelled, summary.Result);
    }

    [Fact]
    public async Task Run_selection_keeps_safe_shutdown_enabled()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.Simple);
        await ApplyDefaultStationAsync(session);

        var leaf = Flatten(session.StepTree)
            .First(n => n.Children.Count == 0
                        && !n.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        var summary = await session.RunSelectionAsync(leaf.Path);
        Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");

        var shutdown = Flatten(session.StepTree)
            .First(n => n.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        Assert.True(shutdown.Enabled, "SafeShutdown must stay enabled under selection mask.");

        // After selection, SafeShutdown should have an executed/pass-like verdict (not missing from the run).
        var shutdownStep = summary.Steps.FirstOrDefault(s =>
            s.StepPath.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase)
            || s.StepType.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        if (shutdownStep is not null)
        {
            Assert.True(
                shutdownStep.Passed
                || string.Equals(shutdown.Verdict, "Pass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shutdown.StatusText, "Pass", StringComparison.OrdinalIgnoreCase),
                $"Expected SafeShutdown executed; verdict={shutdown.Verdict} status={shutdown.StatusText}");
        }
        else
        {
            Assert.True(
                string.Equals(shutdown.Verdict, "Pass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shutdown.StatusText, "Pass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shutdown.StatusText, "Completed", StringComparison.OrdinalIgnoreCase),
                $"Expected SafeShutdown live status after selection; verdict={shutdown.Verdict} status={shutdown.StatusText}");
        }
    }

    [Fact]
    public async Task Run_selection_opt_out_excludes_safe_shutdown_from_mask()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.Simple);
        await ApplyDefaultStationAsync(session);

        var leaf = Flatten(session.StepTree)
            .First(n => n.Children.Count == 0
                        && !n.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        var summary = await session.RunSelectionAsync(leaf.Path, includeCleanup: false);
        Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");

        var shutdownStep = summary.Steps.FirstOrDefault(s =>
            s.StepPath.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase)
            || s.StepType.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        Assert.True(
            shutdownStep is null || !shutdownStep.Passed,
            "includeCleanup:false must not execute SafeShutdown as a passed selection step.");
    }

    [Fact]
    public async Task Interaction_sets_awaiting_and_resume_clears()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.WithInteraction);
        await ApplyDefaultStationAsync(session);

        var changed = new HashSet<string>(StringComparer.Ordinal);
        session.PropertyChanged += (sender, e) =>
        {
            if (!string.IsNullOrEmpty(e.PropertyName))
            {
                _ = changed.Add(e.PropertyName);
            }
        };

        var awaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? firstPromptId = null;
        var promptGate = new object();
        var progress = new SyncProgress<OpenTapProgress>(p =>
        {
            var pending = session.PendingInteraction;
            // Only AwaitingOperator frames are interaction events. Overlapping step-progress
            // ("Running Confirm Sweep Area Clear") can arrive after the first prompt has
            // already set session.IsAwaitingOperator; that tick must not Resume the first
            // prompt before the test asserts.
            if (!p.AwaitingOperator)
            {
                return;
            }

            var request = p.InteractionRequest ?? pending;
            if (request is null)
            {
                return;
            }

            lock (promptGate)
            {
                if (firstPromptId is null)
                {
                    firstPromptId = request.Id;
                    _ = awaiting.TrySetResult(true);
                    return;
                }

                if (string.Equals(firstPromptId, request.Id, StringComparison.Ordinal))
                {
                    return;
                }
            }

            // Later prompts in the same plan must also be cleared so the run can finish.
            session.Resume(BuildContinueResponse(request));
        });

        var runTask = session.RunAsync(progress);
        try
        {
            var saw = await Task.WhenAny(awaiting.Task, Task.Delay(TimeSpan.FromSeconds(30))) == awaiting.Task;
            Assert.True(saw, "Expected IsAwaitingOperator during interaction plan run.");
            Assert.True(session.IsAwaitingOperator);
            var firstPending = session.PendingInteraction;
            Assert.NotNull(firstPending);
            Assert.Contains(nameof(IOpenTapSession.IsAwaitingOperator), changed);
            Assert.Contains(nameof(IOpenTapSession.PendingInteraction), changed);

            session.Resume(BuildContinueResponse(firstPending));

            // Drain any further prompts the progress handler might miss between frames.
            while (!runTask.IsCompleted)
            {
                if (session.IsAwaitingOperator && session.PendingInteraction is { } pending)
                {
                    session.Resume(BuildContinueResponse(pending));
                }

                var done = await Task.WhenAny(runTask, Task.Delay(25));
                if (done == runTask)
                {
                    break;
                }
            }

            var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(session.IsAwaitingOperator);
            Assert.Null(session.PendingInteraction);
            Assert.True(IsTerminal(summary.Result), $"Non-terminal result: {summary.Result}");
        }
        finally
        {
            if (!runTask.IsCompleted)
            {
                session.Abort(safetyStop: true);
                try
                {
                    _ = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                    // drain
                }
            }
        }
    }

    private static OperatorInteractionResponse BuildContinueResponse(OperatorInteractionRequest pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in pending.Fields ?? [])
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Id))
            {
                continue;
            }

            values[field.Id] = field.Kind switch
            {
                OperatorInteractionFieldKind.Number => field.DefaultValue ?? "1",
                OperatorInteractionFieldKind.Boolean => field.DefaultValue ?? "true",
                _ => field.DefaultValue ?? "contract",
            };
        }

        return OperatorInteractionResponse.Continue(pending.Id, values);
    }

    [Fact]
    public async Task Parameters_enumerate_round_trip_and_unknown_key_returns_false()
    {
        var session = await CreateLoadedSessionAsync(ContractPlan.Simple);
        var leaf = Flatten(session.StepTree)
            .First(n => n.Children.Count == 0
                        && !n.Name.Contains("Safe Shutdown", StringComparison.OrdinalIgnoreCase));
        var listed = session.EnumerateParameters(
            OpenTapParameterScope.Step,
            stepPath: leaf.Path,
            includeReadOnly: true,
            listing: OpenTapParameterListing.AllEditable);
        Assert.NotNull(listed);
        Assert.NotEmpty(listed);

        var writable = listed.FirstOrDefault(p =>
                         !p.IsReadOnly
                         && p.Kind != OperatorInteractionFieldKind.Boolean
                         && !string.IsNullOrWhiteSpace(p.MemberKey))
                     ?? listed.FirstOrDefault(p => !p.IsReadOnly && !string.IsNullOrWhiteSpace(p.MemberKey));
        Assert.NotNull(writable);

        var keys = listed.Select(p => p.MemberKey).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var original = writable.Value;
        var next = writable.Kind == OperatorInteractionFieldKind.Boolean
            ? string.Equals(original, "true", StringComparison.OrdinalIgnoreCase) ? "false" : "true"
            : string.Equals(original, "1", StringComparison.Ordinal) ? "2" : "1";
        Assert.True(session.TrySetParameter(writable.MemberKey, next));
        Assert.True(session.TryGetParameter(writable.MemberKey, out var got));
        Assert.Equal(next, got);

        Assert.False(session.TrySetParameter("00000000-0000-0000-0000-000000000000/NotARealMember", "x"));
        Assert.False(session.TryGetParameter("00000000-0000-0000-0000-000000000000/NotARealMember", out _));
    }

    [Fact]
    public async Task Catalog_apis_return_non_null_and_do_not_throw()
    {
        var session = await CreateUnloadedSessionAsync();
        Assert.NotNull(session.ListPluginDirectories());
        Assert.NotNull(session.ListInstalledPackages());
        Assert.NotNull(session.ListDiscoveredDeviceAddresses());

        var loaded = await CreateLoadedSessionAsync(ContractPlan.Simple);
        Assert.NotNull(loaded.ListPluginDirectories());
        Assert.NotNull(loaded.ListInstalledPackages());
        Assert.NotNull(loaded.ListDiscoveredDeviceAddresses());
    }

    [Fact]
    public void Approved_surface_matches_IOpenTapSession()
    {
        var actual = FormatApprovedSurface(typeof(IOpenTapSession));
        var approvedPath = FindApprovedSnapshotPath("IOpenTapSession.approved.txt");
        Assert.True(File.Exists(approvedPath), $"Missing approved snapshot: {approvedPath}");
        var expected = NormalizeNewlines(File.ReadAllText(approvedPath).TrimEnd() + "\n");
        var normalizedActual = NormalizeNewlines(actual.TrimEnd() + "\n");
        Assert.Equal(expected, normalizedActual);
    }

    [Theory]
    [InlineData(typeof(IOpenTapPlanSession), "IOpenTapPlanSession.approved.txt")]
    [InlineData(typeof(IOpenTapRunSession), "IOpenTapRunSession.approved.txt")]
    [InlineData(typeof(IOpenTapStationSession), "IOpenTapStationSession.approved.txt")]
    [InlineData(typeof(IOpenTapHostCatalog), "IOpenTapHostCatalog.approved.txt")]
    public void Approved_surface_matches_focused_session_interface(Type surface, string snapshotFile)
    {
        var actual = FormatApprovedSurface(surface);
        var approvedPath = FindApprovedSnapshotPath(snapshotFile);
        Assert.True(File.Exists(approvedPath), $"Missing approved snapshot: {approvedPath}");
        var expected = NormalizeNewlines(File.ReadAllText(approvedPath).TrimEnd() + "\n");
        var normalizedActual = NormalizeNewlines(actual.TrimEnd() + "\n");
        Assert.Equal(expected, normalizedActual);
    }

    [Fact]
    public void IOpenTapSession_is_aggregate_of_focused_surfaces()
    {
        var aggregate = typeof(IOpenTapSession);
        Assert.Contains(typeof(IOpenTapPlanSession), aggregate.GetInterfaces());
        Assert.Contains(typeof(IOpenTapRunSession), aggregate.GetInterfaces());
        Assert.Contains(typeof(IOpenTapStationSession), aggregate.GetInterfaces());
        Assert.Contains(typeof(IOpenTapHostCatalog), aggregate.GetInterfaces());
    }

    public static TheoryData<ContractPlan> AllPlans()
        => [ContractPlan.Simple, ContractPlan.WithLoop, ContractPlan.WithInteraction];

    protected virtual Task ApplyDefaultStationAsync(IOpenTapSession session)
        => session.ApplyStationAndDutAsync(
            new StationProfile(session.InstrumentSlots.ToDictionary(slot => slot.Name, _ => "MOCK::INSTR0", StringComparer.OrdinalIgnoreCase)),
            new DutIdentity("DUT-CONTRACT", Family: "demo"));

    private static bool IsTerminal(RunResult result)
        => result is RunResult.Passed or RunResult.Failed or RunResult.Error or RunResult.Cancelled;

    private static IEnumerable<OpenTapStepNode> Flatten(IEnumerable<OpenTapStepNode> roots)
    {
        foreach (var node in roots)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    private static string NormalizeNewlines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindApprovedSnapshotPath(string fileName)
    {
        var asmDir = Path.GetDirectoryName(typeof(OpenTapSessionContractTests).Assembly.Location)!;
        var beside = Path.Combine(asmDir, fileName);
        if (File.Exists(beside))
        {
            return beside;
        }

        // Walk up from this source file's project when running from IDE without copy.
        var dir = new DirectoryInfo(asmDir);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "HardwareTest.Session.Contracts", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return beside;
    }

    public static string FormatApprovedSurface(Type type)
    {
        var sb = new StringBuilder();
        _ = sb.AppendLine($"# Approved surface: {type.FullName}");
        _ = sb.AppendLine("# Update this file in the same commit when IOpenTapSession (or a focused surface) changes.");

        // IOpenTapSession is an empty aggregate of focused surfaces — flatten DeclaredOnly
        // members from the type and every Host IOpenTap* interface it implements.
        var members = SurfacesToScan(type)
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .GroupBy(MemberKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(m => m.MemberType)
            .ThenBy(m => m.Name, StringComparer.Ordinal);

        foreach (var member in members)
        {
            switch (member)
            {
                case PropertyInfo prop:
                    _ = sb.Append("prop ").Append(TypeName(prop.PropertyType)).Append(' ').Append(prop.Name);
                    _ = sb.Append(" {");
                    if (prop.CanRead) _ = sb.Append(" get;");
                    if (prop.CanWrite) _ = sb.Append(" set;");
                    _ = sb.AppendLine(" }");
                    break;
                case MethodInfo method when method.IsSpecialName:
                    break;
                case MethodInfo method:
                    _ = sb.Append("method ").Append(TypeName(method.ReturnType)).Append(' ').Append(method.Name).Append('(');
                    _ = sb.Append(string.Join(", ", method.GetParameters().Select(FormatParam)));
                    _ = sb.AppendLine(")");
                    break;
                case EventInfo evt:
                    _ = sb.Append("event ").Append(TypeName(evt.EventHandlerType!)).Append(' ').AppendLine(evt.Name);
                    break;
            }
        }

        // INotifyPropertyChanged.PropertyChanged is inherited — include it when applicable.
        if (typeof(System.ComponentModel.INotifyPropertyChanged).IsAssignableFrom(type))
        {
            _ = sb.AppendLine("event System.ComponentModel.PropertyChangedEventHandler PropertyChanged");
        }

        return sb.ToString();
    }

    private static IEnumerable<Type> SurfacesToScan(Type type)
    {
        yield return type;
        foreach (var iface in type.GetInterfaces())
        {
            if (iface == typeof(System.ComponentModel.INotifyPropertyChanged))
            {
                continue;
            }

            if (iface.Namespace != typeof(IOpenTapSession).Namespace)
            {
                continue;
            }

            if (!iface.Name.StartsWith("IOpenTap", StringComparison.Ordinal))
            {
                continue;
            }

            yield return iface;
        }
    }

    private static string MemberKey(MemberInfo member)
        => member switch
        {
            MethodInfo method => $"M:{method.Name}({string.Join(",", method.GetParameters().Select(p => p.ParameterType.FullName))})",
            PropertyInfo prop => $"P:{prop.Name}",
            EventInfo evt => $"E:{evt.Name}",
            _ => $"{member.MemberType}:{member.Name}",
        };

    private static string FormatParam(ParameterInfo p)
    {
        var prefix = p.IsOut ? "out " : p.ParameterType.IsByRef && !p.IsOut ? "ref " : string.Empty;
        var type = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
        return $"{prefix}{TypeName(type)} {p.Name}";
    }

    private static string TypeName(Type type)
    {
        if (type == typeof(void)) return "void";
        if (type == typeof(string)) return "string";
        if (type == typeof(bool)) return "bool";
        if (type == typeof(int)) return "int";
        if (type == typeof(double)) return "double";
        if (type.IsGenericType)
        {
            var name = type.Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            if (tick > 0) name = name[..tick];
            var args = string.Join(", ", type.GetGenericArguments().Select(TypeName));
            return $"{type.Namespace}.{name}<{args}>";
        }

        if (type.IsArray)
        {
            return TypeName(type.GetElementType()!) + "[]";
        }

        return type.FullName ?? type.Name;
    }
}

/// Invokes <see cref="IProgress{T}.Report"/> handlers inline (no sync-context hop).
file sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
