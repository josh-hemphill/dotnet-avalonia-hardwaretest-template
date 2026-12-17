using System.Text;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using InstrumentComponents.IO;
using Xunit;
using DutIdentity = HardwareTest.Examples.AdvancedProcedure.DutIdentity;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class TypedDutHelperTests
{
    [Fact]
    public void Scripted_native_runs_apply_and_retire_the_named_mock_serial_binding()
    {
        using var directory = new TempDataDirectory();
        var serial = new SerialDutPort { Name = "Serial fixture", Address = "COM147", StationSerialSlot = "fixture" };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = serial });
        var context = new StationDeviceContext("fixture", []);
        var mappings = StationSerialEndpoint.Canonicalize([new("Fixture", "mock::serial", 9600, 500)], allowMock: true)
            .ToDictionary(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var overlay = PlanDeviceOverlay.Apply(plan, context, mappings, scriptedNativeGpib: true, stationDataDirectory: directory.Path);
            serial.Open();
            Assert.Equal("SIM-001", serial.ReadIdentity().Serial);
            serial.Close();
        }

        Assert.Equal("COM147", serial.Address);
        _ = Assert.Throws<InvalidOperationException>(serial.Open);
        Assert.False(Directory.Exists(Path.Combine(directory.Path, "serial-claims")));
    }

    [Theory]
    [InlineData("COM147", null, "needs a mock mapping")]
    [InlineData("MOCK::UNKNOWN", null, "no mock provider")]
    [InlineData("MOCK::SERIAL", "COM147", "conflicts with the run's address override")]
    public void Scripted_serial_admission_refuses_unqualified_mappings_before_apply(string mapped, string? addressOverride, string reason)
    {
        var serial = new SerialDutPort { Name = "Serial fixture", Address = "COM147", StationSerialSlot = "fixture" };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = serial });
        var addresses = addressOverride is null ? null : new Dictionary<string, string> { [serial.Name] = addressOverride };
        var context = new StationDeviceContext("fixture", [], addresses);
        var mappings = new Dictionary<string, StationSerialEndpoint> { ["fixture"] = new("fixture", mapped) };

        var error = Assert.Throws<InvalidOperationException>(() =>
            PlanDeviceOverlay.Apply(plan, context, mappings, scriptedNativeGpib: true, stationDataDirectory: "unused"));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Equal("COM147", serial.Address);
        Assert.False(serial.IsConnected);
        _ = Assert.Throws<InvalidOperationException>(serial.Open);
    }

    [Fact]
    public async Task Debug_binding_cannot_replace_a_station_serial_mapping()
    {
        using var directory = new TempDataDirectory();
        var path = Path.Combine(directory.Path, "managed.TapPlan");
        var serial = new SerialDutPort { Name = "Serial fixture", StationSerialSlot = "fixture", Address = "COM147" };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = serial });
        plan.Save(path);

        var session = new OpenTapSession(new AppSettings { SerialEndpoints = [new("fixture", "COM148")] });
        await session.LoadPlanAsync(path);
        var before = Assert.Single(session.InstrumentSlots, slot => slot.Name == serial.Name);
        Assert.Equal("COM148", before.ResourceName);
        Assert.False(session.TryBindSlotResource("serial FIXTURE", "COM149"));
        Assert.Same(before, Assert.Single(session.InstrumentSlots, slot => slot.Name == serial.Name));
        Assert.False(Directory.Exists(Path.Combine(directory.Path, "serial-claims")));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void Native_serial_preflight_and_runtime_agree_on_duplicate_owners(bool mappedFirst, bool mappedSecond, bool shared)
    {
        _ = PublishedLibraryMetadataFixture.Assembly;
        using var directory = new TempDataDirectory();
        var path = Path.Combine(directory.Path, "serial.TapPlan");
        static SerialDutPort Port(string name, bool mapped)
        {
            return new SerialDutPort
            {
                Name = name,
                Address = mapped ? "COM147" : "mock::SERIAL",
                StationSerialSlot = mapped ? "fixture" : null,
            };
        }
        var first = Port("DUT A", mappedFirst);
        var second = shared ? first : Port("DUT B", mappedSecond);
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = first });
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = second });
        plan.Save(path);
        var settings = new AppSettings
        {
            UseMockVisa = true,
            NativeGpibEndpoints = [new("GPIB247::7::INSTR", DriverId: "keysight.34401a", Commissioning: "GpibScpiRevision2Confirmed")],
            NativeGpibSimulation = new("transcript.json", new string('0', 64)),
            SerialEndpoints = [new("Fixture", "MOCK::SERIAL")],
        };
        var report = PlanContractValidator.ValidateFile(path, new()
        {
            Settings = settings,
            ValidateNativeInventory = true,
            ValidateStationSerialBindings = true,
            EnablePhysicalExecution = false,
        });
        Assert.DoesNotContain(report.Findings, finding => finding.Code is "NATIVE_INVENTORY" or PlanContractValidator.Codes.PlanLoadFailed);
        var loaded = global::OpenTap.TestPlan.Load(path);
        LogicalInstrumentBindings.Canonicalize(loaded, path);
        var mappings = StationSerialEndpoint.Canonicalize(settings.SerialEndpoints, allowMock: true)
            .ToDictionary(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase);
        PlanDeviceOverlay Apply()
        {
            return PlanDeviceOverlay.Apply(loaded, new StationDeviceContext("serial", []), mappings,
                scriptedNativeGpib: true, stationDataDirectory: directory.Path);
        }
        var issues = report.Findings.Where(finding => finding.Code == PlanContractValidator.Codes.StationSerialBinding);
        if (shared)
        {
            Assert.Empty(issues);
            using var binding = Apply();
        }
        else
        {
            Assert.Contains("cannot share endpoint", Assert.Single(issues).Message);
            Assert.Contains("cannot share endpoint", Assert.Throws<InvalidOperationException>(Apply).Message);
        }

        Assert.All(InstrumentResourceAccess.CollectFromPlan(loaded), instrument => Assert.False(instrument.IsConnected));
        Assert.False(Directory.Exists(Path.Combine(directory.Path, "serial-claims")));
    }

    [Fact]
    public void Mock_serial_endpoint_has_one_owner_after_normalization()
    {
        var error = Assert.Throws<InvalidDataException>(() => StationSerialEndpoint.Canonicalize(
            [new("first", "mock::SERIAL"), new("second", "MOCK::serial")], allowMock: true));
        Assert.Contains("assigned to multiple slots", error.Message);
    }

    [Fact]
    public void Deployed_serial_plan_resolves_exact_station_slots_during_passive_validation()
    {
        using var directory = new TempDataDirectory();
        var path = Path.Combine(directory.Path, "mapped.TapPlan");
        var owner = new SerialDutPort { Name = "Serial fixture", StationSerialSlot = "fixture", EnablePhysicalPort = true };
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new FixtureProcedureStep { Serial = owner });
        plan.Save(path);
        var settings = new AppSettings { OpenTapPluginDirectories = [Path.GetDirectoryName(typeof(SerialDutPort).Assembly.Location)!] };
        var options = new PlanContractOptions { Settings = settings, TrustConfiguredPluginDirectories = true, ValidateStationSerialBindings = true };
        static bool HasBindingError(PlanContractFinding finding)
        {
            return finding.Code == PlanContractValidator.Codes.StationSerialBinding;
        }
        var missing = PlanContractValidator.ValidateFile(path, options);
        Assert.Contains(missing.Findings, HasBindingError);
        settings.SerialEndpoints = [new("Fixture", "COM147")];
        var mapped = PlanContractValidator.ValidateFile(path, options);
        Assert.DoesNotContain(mapped.Findings, HasBindingError);
        Assert.DoesNotContain(mapped.Findings, finding => finding.Code == PlanContractValidator.Codes.PlanLoadFailed);
        Assert.False(Directory.Exists(Path.Combine(directory.Path, "serial-claims")));
    }

    [Fact]
    public void Raw_serial_plan_with_station_scope_obeys_an_existing_durable_claim()
    {
        var directory = Directory.CreateTempSubdirectory();
        var endpoint = Endpoint();
        try
        {
            var original = StationSerialClaim.Begin(directory.FullName, endpoint, Guid.NewGuid());
            var opens = 0;
            var resource = new SerialDutPort((_, _) => { opens++; return new Bytes("PONG\n"); })
            {
                Address = endpoint.ToLowerInvariant(),
                EnablePhysicalPort = true,
            };
            using var binding = resource.ApplyStationSerialEndpoint(null, directory.FullName);
            _ = Assert.Throws<InvalidOperationException>(resource.Open);
            Assert.Equal(0, opens);
            original.CloseCleanly();
            resource.Open();
            Assert.True(resource.Ping());
            resource.Close();
            Assert.Equal(1, opens);
            Assert.Empty(Directory.GetFiles(Path.Combine(directory.FullName, "serial-claims"), "*.claim"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Peer_boundary_evidence_is_readonly_in_reflection_metadata()
    {
        var diagnostic = typeof(SerialDutPort).GetProperty(nameof(SerialDutPort.PeerBoundaryGeneration))!;
        Assert.False(diagnostic.CanWrite);
        Assert.Null(diagnostic.SetMethod);
    }

    private static ISerialBoundaryAudit Audit() => new MemoryAudit();
    private sealed class MemoryAudit : ISerialBoundaryAudit
    { public void Record(SerialPeerBoundaryConfirmation confirmation) { if (confirmation.ConfirmationId == Guid.Empty) throw new InvalidOperationException("Missing assertion identity"); } }
    private static int _endpoint;
    private static string Endpoint() => "COM" + (10000 + Interlocked.Increment(ref _endpoint));
    [Fact]
    public void Shared_mock_executes_typed_codec_through_checked_bytes()
    {
        var resource = new SerialDutPort(); resource.Open();
        try
        {
            Assert.Equal(new DutIdentity("Example Instruments", "Signal Board", "SIM-001", "1.0"), resource.ReadIdentity());
            Assert.True(resource.Ping()); Assert.Equal(DutStatus.Ready, resource.ReadStatus());
            Assert.Equal(0.496, resource.ReadCurrentAmperes()); Assert.Equal(1036u, resource.ReadCounter());
        }
        finally { resource.Close(); }
    }
    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("4294967296")]
    [InlineData("12345678901")]
    [InlineData("1 ")]
    public void Counter_grammar_refuses_sign_fraction_overflow_or_padding(string reply)
        => Assert.Throws<DutParseException>(() => DutProtocol.Counter(reply));
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e999")]
    [InlineData("1,2")]
    [InlineData(" 1")]
    public void Current_grammar_refuses_nonfinite_or_noncanonical_tokens(string reply)
        => Assert.Throws<DutParseException>(() => DutProtocol.Current(reply));
    [Fact]
    public void Complete_parse_and_rejection_failures_preserve_a_clean_session()
    {
        var bytes = new Bytes("-1\r\n", "ERR RANGE\n", "12\n");
        var resource = new SerialDutPort((_, _) => bytes) { Address = Endpoint(), EnablePhysicalPort = true }; resource.Open();
        try
        {
            _ = Assert.Throws<DutParseException>(() => resource.ReadCounter());
            Assert.Equal("RANGE", Assert.Throws<DutRejectedException>(() => resource.ReadCounter()).Code);
            Assert.Equal(12u, resource.ReadCounter()); Assert.Equal(3, bytes.Commands);
        }
        finally { resource.Close(); }
        Assert.Equal(1, bytes.Closes);
    }
    [Fact]
    public void Surplus_frame_retains_generation_tombstone_until_supervised_boundary_after_actual_close()
    {
        var endpoint = Endpoint(); var bytes = new Bytes("PONG\nlate");
        var resource = new SerialDutPort((_, _) => bytes) { Address = endpoint, EnablePhysicalPort = true }; resource.Open();
        _ = Assert.Throws<LineExchangeException>(() => resource.Ping()); var generation = resource.PeerBoundaryGeneration!.Value;
        _ = Assert.Throws<LineExchangeException>(() => resource.Ping()); Assert.Equal(1, bytes.Commands);
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, generation, true, Audit()));
        resource.Close(); Assert.Equal(1, bytes.Closes); Assert.Equal(generation, resource.PeerBoundaryGeneration);
        var replacement = new SerialDutPort((_, _) => new Bytes("PONG\n")) { Address = endpoint.ToLowerInvariant(), EnablePhysicalPort = true };
        _ = Assert.Throws<InvalidOperationException>(replacement.Open);
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, Guid.NewGuid(), true, Audit()));
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, generation, false, Audit()));
        var confirmation = SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, generation, true, Audit());
        Assert.Equal(generation, confirmation.FailedGeneration); Assert.Equal(endpoint, confirmation.Endpoint);
        Assert.Contains(confirmation, SerialEndpointOwnership.PeerBoundaryConfirmations);
        replacement.Open(); try { Assert.True(replacement.Ping()); } finally { replacement.Close(); }
    }
    [Fact]
    public void Failed_actual_close_never_releases_owner_or_allows_boundary_confirmation()
    {
        var endpoint = Endpoint(); var bytes = new Bytes("PONG\n") { FailClose = true };
        var resource = new SerialDutPort((_, _) => bytes) { Address = endpoint, EnablePhysicalPort = true }; resource.Open(); Assert.True(resource.Ping());
        _ = Assert.ThrowsAny<Exception>(resource.Close); var generation = resource.PeerBoundaryGeneration!.Value;
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, generation, true, Audit()));
        var replacement = new SerialDutPort((_, _) => new Bytes("PONG\n")) { Address = endpoint, EnablePhysicalPort = true };
        _ = Assert.Throws<InvalidOperationException>(replacement.Open); Assert.Equal(1, bytes.Closes);
    }
    [Fact]
    public void Permission_configuration_and_predispatch_stop_refuse_before_port_access()
    {
        int opens = 0; var bytes = new Bytes("PONG\n");
        var resource = new SerialDutPort((_, _) => { opens++; return bytes; }) { Address = Endpoint() };
        _ = Assert.Throws<InvalidOperationException>(resource.Open); Assert.Equal(0, opens);
        resource.EnablePhysicalPort = true; resource.Open(); using var stop = new CancellationTokenSource(); stop.Cancel();
        _ = Assert.Throws<OperationCanceledException>(() => resource.Ping(stop.Token)); Assert.Equal(0, opens);
        resource.BaudRate++; _ = Assert.Throws<InvalidOperationException>(() => resource.Ping()); Assert.Equal(0, opens);
        resource.BaudRate--; Assert.True(resource.Ping()); resource.Close(); Assert.Equal(1, opens);
    }
    [Fact]
    public async Task Concurrent_close_is_refused_without_releasing_a_live_exchange()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var endpoint = Endpoint(); var bytes = new Bytes("PONG\n") { OnWrite = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); } };
        var resource = new SerialDutPort((_, _) => bytes) { Address = endpoint, EnablePhysicalPort = true }; resource.Open();
        var operation = Task.Run(() => resource.Ping());
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); _ = Assert.Throws<InvalidOperationException>(resource.Close);
            var competitor = new SerialDutPort((_, _) => new Bytes("PONG\n")) { Address = endpoint, EnablePhysicalPort = true };
            _ = Assert.Throws<InvalidOperationException>(competitor.Open); Assert.Equal(0, bytes.Closes);
        }
        finally { release.Set(); }
        Assert.True(await operation); resource.Close(); Assert.Equal(1, bytes.Closes);
    }
    [Fact]
    public void Uncertain_lazy_open_is_fenced_before_any_second_provider_attempt()
    {
        int opens = 0; var bytes = new Bytes("PONG\n"); var endpoint = Endpoint();
        var resource = new SerialDutPort((_, _) => { if (++opens == 1) throw new IOException("Uncertain open"); return bytes; })
        { Address = endpoint, EnablePhysicalPort = true };
        resource.Open(); _ = Assert.Throws<IOException>(() => resource.Ping());
        _ = Assert.Throws<InvalidOperationException>(() => resource.Ping()); Assert.Equal(1, opens);
        Assert.Equal(0, bytes.Commands); _ = Assert.Throws<InvalidOperationException>(resource.Close);
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint));
    }
    [Fact]
    public void Audit_failure_retains_tombstone_and_success_is_durable_before_reownership()
    {
        var endpoint = Endpoint(); var claim = SerialEndpointOwnership.Acquire(endpoint); claim.MarkUncertain(); claim.RecordCloseTerminal(true);
        _ = Assert.Throws<IOException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, new RejectAudit()));
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint));
        var path = Path.Combine(Path.GetTempPath(), "serial-audit-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            var receipt = SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, new SerialBoundaryFileAudit(path));
            var line = Assert.Single(File.ReadAllLines(path)); Assert.Contains(receipt.ConfirmationId.ToString("D"), line);
            Assert.Contains(claim.Generation.ToString("D"), line); Assert.Contains(endpoint, line);
            SerialEndpointOwnership.Acquire(endpoint).RecordCloseTerminal(true);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public void Lazy_open_may_finish_after_deadline_but_must_not_send_a_late_command()
    {
        var bytes = new Bytes("PONG\n");
        var resource = new SerialDutPort((_, _) => { Thread.Sleep(50); return bytes; })
        { Address = Endpoint(), EnablePhysicalPort = true, TimeoutMs = 10 };
        resource.Open(); try { _ = Assert.Throws<TimeoutException>(() => resource.Ping()); Assert.Equal(0, bytes.Commands); }
        finally { resource.Close(); }
        Assert.Equal(1, bytes.Closes);
    }
    private sealed class RejectAudit : ISerialBoundaryAudit
    { public void Record(SerialPeerBoundaryConfirmation confirmation) => throw new IOException("Audit unavailable"); }
    private sealed class Bytes(params string[] replies) : IBoundedBytePort
    {
        private readonly Queue<string> _replies = new(replies); private readonly Queue<byte> _ready = []; private readonly List<byte> _request = [];
        internal int Commands, Closes; internal bool FailClose; internal Action? OnWrite;
        public int? BufferedByteCount => _ready.Count;
        public int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining)
        {
            OnWrite?.Invoke(); int count = Math.Min(2, buffer.Length);
            foreach (byte b in buffer[..count])
            {
                if (b != 10)
                {
                    _request.Add(b);
                }
                else { Commands++; foreach (byte reply in Encoding.ASCII.GetBytes(_replies.Dequeue())) _ready.Enqueue(reply); _request.Clear(); }
            }
            return count;
        }
        public int Read(Span<byte> buffer, TimeSpan remaining)
        { int count = 0; while (count < Math.Min(buffer.Length, 2) && _ready.TryDequeue(out var b)) buffer[count++] = b; return count; }
        public void Dispose() { Closes++; if (FailClose) throw new IOException("Synthetic actual resource close failed"); }
    }
}
