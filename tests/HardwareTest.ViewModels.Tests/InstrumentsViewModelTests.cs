using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Instruments;
using HardwareTest.OpenTap.Host;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class InstrumentsViewModelTests
{
    private static InstrumentsViewModel CreateVm(
        FakeSettingsStore? store = null,
        FakeOpenTapSession? openTap = null,
        IVisaSessionFactory? visaSessions = null,
        IBenchOperationCoordinator? bench = null,
        IStationIdnStore? idnStore = null,
        OperatorSession? session = null)
        => new(
            store ?? new FakeSettingsStore(),
            new FakeVisaDiscovery(),
            openTap ?? new FakeOpenTapSession(),
            visaSessions ?? new MockVisaSessionFactory(new VisaSessionGate()),
            operatorSession: session,
            bench: bench,
            idnStore: idnStore);

    [Fact]
    public async Task RefreshSlots_shows_plan_slot_overrides()
    {
        var vm = CreateVm();
        await vm.RefreshSlotsCommand.ExecuteAsync();
        Assert.True(vm.SlotOverrides.Count > 0, vm.Status);
        Assert.Contains(vm.SlotOverrides, s => s.SlotName == "DMM");
    }

    [Fact]
    public async Task Station_serial_uses_the_mapped_address_and_can_clear_a_stale_plan_override()
    {
        var vm = CreateVm();
        var slot = new SlotOverrideItemViewModel("fixture", "Fixture program", new OpenTapInstrumentSlot
        {
            Name = "DUT serial", TypeName = "Serial DUT", RoleHint = "serial", ResourceName = "MOCK::SERIAL", StationSerialSlot = "dut-link",
        }, "COM147", useMockVisa: true);
        vm.SlotOverrides.Add(slot);
        vm.SelectedSlot = slot;
        Assert.False(vm.CanEditSelectedOverride);
        Assert.Equal("MOCK::SERIAL", slot.EffectiveResource);
        Assert.Contains("Clear the saved plan override", slot.ConfigurationIssue, StringComparison.Ordinal);

        await vm.ClearOverrideCommand.ExecuteAsync();
        Assert.Empty(slot.ConfigurationIssue);
        Assert.Equal("Station mapped", slot.StatusText);
    }

    [Fact]
    public async Task Apply_and_save_override_persists_plan_slot()
    {
        var store = new FakeSettingsStore();
        var vm = CreateVm(store);
        await vm.RefreshSlotsCommand.ExecuteAsync();
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        vm.SelectedSlot = vm.SlotOverrides[0];
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        await vm.ApplySelectedResourceCommand.ExecuteAsync();
        Assert.Equal(vm.DiscoveredVisa[0].Resource, vm.SelectedSlot.OverrideResource);
        Assert.True(vm.SelectedSlot.IsOverridden);
        Assert.Equal("Overridden", vm.SelectedSlot.StatusText);
        await vm.SaveCommand.ExecuteAsync();
        Assert.Contains(store.AppSettings.PlanSlotOverrides, o =>
            o.SlotName == "DMM" && o.Resource == vm.DiscoveredVisa[0].Resource);
    }

    [Fact]
    public async Task Discover_title_prefers_description_subtitle_shows_interface()
    {
        var vm = CreateVm();
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        Assert.True(vm.DiscoveredVisa.Count >= 1);
        var item = vm.DiscoveredVisa.First(d => !string.Equals(d.Description, d.Resource, StringComparison.Ordinal));
        Assert.Equal(item.Description, item.Title);
        Assert.Contains("MOCK", item.Subtitle, StringComparison.OrdinalIgnoreCase);
        Assert.True(item.SupportsMessageQuery);
    }

    [Fact]
    public async Task Apply_from_OpenTAP_selection_sets_override()
    {
        var openTap = new FakeOpenTapSession();
        var vm = CreateVm(openTap: openTap);
        await vm.RefreshSlotsCommand.ExecuteAsync();
        await vm.RefreshOpenTapDiscoverCommand.ExecuteAsync();
        Assert.NotEmpty(vm.DiscoveredOpenTap);
        vm.SelectedSlot = vm.SlotOverrides[0];
        vm.SelectedOpenTap = vm.DiscoveredOpenTap[0];
        await vm.ApplySelectedResourceCommand.ExecuteAsync();
        Assert.Equal(vm.DiscoveredOpenTap[0].Address, vm.SelectedSlot.OverrideResource);
        Assert.Contains("OpenTAP", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Selecting_VISA_clears_OpenTAP_selection()
    {
        var vm = CreateVm();
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        await vm.RefreshOpenTapDiscoverCommand.ExecuteAsync();
        vm.SelectedOpenTap = vm.DiscoveredOpenTap[0];
        Assert.NotNull(vm.SelectedOpenTap);
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        Assert.NotNull(vm.SelectedVisa);
        Assert.Null(vm.SelectedOpenTap);
    }

    [Fact]
    public async Task Query_IDN_fills_summary_for_selected_VISA()
    {
        var vm = CreateVm();
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.True(vm.SelectedVisa.HasIdn);
        Assert.Contains("MOCK", vm.SelectedVisa.IdnSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IDN", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Query_IDN_works_for_OpenTAP_selection()
    {
        var vm = CreateVm();
        await vm.RefreshOpenTapDiscoverCommand.ExecuteAsync();
        vm.SelectedOpenTap = vm.DiscoveredOpenTap[0];
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.True(vm.SelectedOpenTap.HasIdn);
        Assert.False(string.IsNullOrWhiteSpace(vm.SelectedOpenTap.IdnSummary));
    }

    [Fact]
    public async Task Query_IDN_refused_when_bench_holds_a_run()
    {
        var bench = new BenchOperationCoordinator();
        Assert.True(bench.TryEnter(BenchOperation.Run, out var lease, out _));
        using (lease)
        {
            var vm = CreateVm(bench: bench);
            await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
            vm.SelectedVisa = vm.DiscoveredVisa[0];
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Contains("run", vm.Status, StringComparison.OrdinalIgnoreCase);
            Assert.False(vm.SelectedVisa.HasIdn);
        }
    }

    [Fact]
    public async Task Model_without_identity_support_has_manual_guidance_and_refuses_the_diagnostic_before_open()
    {
        var factory = new RefusingVisaFactory();
        var vm = CreateVm(visaSessions: factory);
        vm.SlotOverrides.Clear();
        vm.SlotOverrides.Add(new SlotOverrideItemViewModel("native", "Native counter", new OpenTapInstrumentSlot
        {
            Name = "Counter",
            TypeName = "HP 5334A",
            RoleHint = "counter",
            ResourceName = "MOCK::NATIVE",
            SupportsIdentityQuery = false
        }, null, useMockVisa: true));
        vm.FocusProgram("native", "Counter");
        Assert.DoesNotContain("Query *IDN?", vm.CommissionTitle);
        Assert.Contains("station connection", vm.CommissionHint);
        Assert.Contains("model and asset labels", vm.CommissionHint);
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, factory.Opens);
        Assert.Contains("station connection", vm.Status);
        Assert.Contains("Verify the model and asset label manually", vm.Status);
        Assert.False(vm.SelectedSlot!.HasLastIdn);
    }

    private sealed class RefusingVisaFactory : IVisaSessionFactory
    {
        public int Opens;
        public Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
        {
            _ = resourceName;
            _ = cancellationToken;
            Opens++; throw new InvalidOperationException("Diagnostic unexpectedly allocated a transport.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_saved_slot_stays_pending_after_address_edits_and_never_opens_identity(bool deployment)
    {
        var store = new FakeSettingsStore();
        if (deployment)
        {
            store.Provenance = [new SettingProvenance
            {
                Key = nameof(AppSettings.PlanSlotOverrides), EffectiveValue = "[]", Source = SettingSource.Environment,
            }];
        }
        var factory = new RefusingVisaFactory();
        var vm = CreateVm(store, visaSessions: factory);
        vm.SlotOverrides.Clear();
        var slot = new SlotOverrideItemViewModel("portable", "Portable counter", new OpenTapInstrumentSlot
        {
            Name = "Counter",
            TypeName = "HP 5334A",
            RoleHint = "counter",
            ResourceName = "MOCK::RAW",
            ConfigurationWarning = "Station inventory or commissioning remains unresolved.",
        }, null, useMockVisa: true);
        vm.SlotOverrides.Add(slot);
        vm.FocusProgram("portable", "Counter");
        Assert.Equal(deployment, vm.BindingsReadOnly);
        Assert.Equal("Station commissioning pending", slot.StatusText);
        Assert.Contains("station composition", vm.CommissionHint);
        if (deployment) Assert.Contains(vm.BindingOwnershipHint, vm.CommissionHint);
        else Assert.Contains("Save any address changes", vm.CommissionHint);
        Assert.Contains("pending", vm.ReadinessSummary, StringComparison.OrdinalIgnoreCase);
        slot.OverrideResource = "MOCK::EDIT";
        Assert.Equal("MOCK::RAW", slot.PlanDefaultResource);
        Assert.Equal("Station commissioning pending", slot.StatusText);
        slot.OverrideResource = "";
        Assert.Equal("MOCK::RAW", slot.EffectiveResource);
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, factory.Opens);
        Assert.Contains("station commissioning", vm.Status);
        Assert.False(slot.HasLastIdn);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Pending_slot_does_not_hide_unbound_or_mock_off_guidance(bool deployment, bool mockConflict)
    {
        var store = new FakeSettingsStore();
        store.AppSettings.UseMockVisa = false;
        if (deployment)
        {
            store.Provenance = [new SettingProvenance
            {
                Key = nameof(AppSettings.PlanSlotOverrides), EffectiveValue = "[]", Source = SettingSource.Environment,
            }];
        }
        var vm = CreateVm(store);
        vm.SlotOverrides.Clear();
        foreach (var declaration in new[]
        {
            new OpenTapInstrumentSlot { Name = "Pending", TypeName = "Counter", RoleHint = "counter", ResourceName = "GPIB0::7::INSTR", ConfigurationWarning = "Commissioning unresolved." },
            new OpenTapInstrumentSlot { Name = "NeedsBinding", TypeName = "DMM", RoleHint = "dmm", ResourceName = mockConflict ? "MOCK::DMM" : "" },
        })
        {
            vm.SlotOverrides.Add(new("portable", "Portable plan", declaration, null, useMockVisa: false));
        }
        vm.FocusProgram("portable", "Pending");
        Assert.Equal(deployment, vm.BindingsReadOnly);
        Assert.Equal("Station commissioning pending", vm.SelectedSlot!.StatusText);
        Assert.Contains("pending", vm.ReadinessSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(mockConflict ? "mock VISA is off" : "unbound", vm.ReadinessSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(deployment ? "Deployment bindings need attention" : mockConflict ? "2 · Bind slot" : "1 · Discover", vm.CommissionTitle);
        Assert.Contains(deployment ? vm.BindingOwnershipHint : mockConflict ? "real resource" : "Discover", vm.CommissionHint);
    }

    [Theory]
    [InlineData(false, "warning")]
    [InlineData(true, "warning")]
    [InlineData(false, "issue")]
    [InlineData(true, "issue")]
    [InlineData(false, "unsupported")]
    [InlineData(true, "unsupported")]
    public async Task Discovered_shared_address_checks_all_declarations_in_either_order(bool reverse, string concern)
    {
        var factory = new RefusingVisaFactory();
        var vm = CreateVm(visaSessions: factory);
        vm.SlotOverrides.Clear();
        var declarations = new[]
        {
            new OpenTapInstrumentSlot { Name = "Ready", TypeName = "DMM", RoleHint = "dmm", ResourceName = "MOCK::SHARED", SupportsIdentityQuery = true },
            new OpenTapInstrumentSlot
            {
                Name = "Constrained",
                TypeName = "Counter",
                RoleHint = "counter",
                ResourceName = "MOCK::SHARED",
                ConfigurationWarning = concern == "warning" ? "Unresolved." : "",
                ConfigurationIssue = concern == "issue" ? "Invalid." : "", SupportsIdentityQuery = concern != "unsupported",
            },
        };
        foreach (var declaration in reverse ? declarations.Reverse() : declarations)
            vm.SlotOverrides.Add(new("shared", "Shared plan", declaration, null, useMockVisa: true));
        vm.FocusProgram("shared");
        vm.SelectedSlot = null;
        vm.SelectedVisa = new DiscoveredResourceItem { Resource = "MOCK::SHARED", Description = "Shared", SupportsMessageQuery = true };
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, factory.Opens);
        Assert.Contains(concern == "unsupported" ? "unavailable" : "station commissioning", vm.Status);
        if (concern != "unsupported") Assert.Contains("shared/Constrained", vm.Status);
        // A slot selected elsewhere must not hide matching declarations either.
        vm.SelectedSlot = new("other", "Other plan", new OpenTapInstrumentSlot
        {
            Name = "Other",
            TypeName = "DMM",
            RoleHint = "dmm",
            ResourceName = "MOCK::OTHER",
        }, null, useMockVisa: true);
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.Equal(0, factory.Opens);
    }

    [Fact]
    public async Task Query_IDN_refused_when_bench_holds_a_device_transfer()
    {
        var bench = new BenchOperationCoordinator();
        Assert.True(bench.TryEnter(BenchOperation.DeviceTransfer, out var lease, out _));
        using (lease)
        {
            var vm = CreateVm(bench: bench);
            await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
            vm.SelectedVisa = vm.DiscoveredVisa[0];
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.Contains("device transfer", vm.Status, StringComparison.OrdinalIgnoreCase);
            Assert.False(vm.SelectedVisa.HasIdn);
        }
    }

    [Fact]
    public async Task Query_IDN_succeeds_when_coordinator_is_idle()
    {
        var bench = new BenchOperationCoordinator();
        var vm = CreateVm(bench: bench);
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        await vm.QuerySelectedIdnCommand.ExecuteAsync();
        Assert.True(vm.SelectedVisa.HasIdn);
        Assert.Null(bench.Current);
    }

    [Fact]
    public async Task Query_IDN_releases_bench_when_ui_dispatch_fails()
    {
        var bench = new BenchOperationCoordinator();
        var vm = CreateVm(bench: bench);
        await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
        vm.SelectedVisa = vm.DiscoveredVisa[0];
        var calls = 0;
        vm.UiScheduler = action =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("dispatcher failed");
            }

            action();
        };

        await vm.QuerySelectedIdnCommand.ExecuteAsync();

        Assert.Null(bench.Current);
        Assert.Contains("dispatcher failed", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(bench.TryEnter(BenchOperation.ModeSwap, out var lease, out _));
        lease!.Dispose();
    }

    [Fact]
    public async Task Plan_filter_limits_visible_slots_and_focus_program_selects_slot()
    {
        var vm = CreateVm();
        await vm.RefreshSlotsCommand.ExecuteAsync();
        Assert.True(vm.SlotOverrides.Count > 0, vm.Status);
        Assert.Contains(vm.PlanFilterOptions, p => p == InstrumentsViewModel.AllPlanFilter);

        var sampleName = vm.SlotOverrides.First(s =>
            string.Equals(s.PlanId, "sample", StringComparison.OrdinalIgnoreCase)).PlanDisplayName;
        vm.FocusProgram("sample", "DMM");

        Assert.Equal(sampleName, vm.PlanFilter);
        Assert.True(vm.VisibleSlots.All(s =>
            string.Equals(s.PlanId, "sample", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("DMM", vm.SelectedSlot?.SlotName);
        Assert.True(vm.ShowCommissionStrip);
        Assert.False(string.IsNullOrWhiteSpace(vm.ReadinessSummary));
    }

    [Fact]
    public async Task Refresh_preserves_commissioning_program_and_slot_instead_of_reverting_to_another_session_program()
    {
        var session = new OperatorSession();
        session.SelectProgram("sample", "", "Sample Hardware Suite (Demo)");
        var vm = CreateVm(session: session);
        Assert.NotEmpty(vm.VisibleSlots);
        Assert.All(vm.VisibleSlots, slot => Assert.Equal("sample", slot.PlanId));
        var target = vm.SlotOverrides.First(slot => slot.PlanId != "sample");
        vm.FocusProgram(target.PlanId, target.SlotName);
        var filter = vm.PlanFilter;
        await vm.RefreshSlotsCommand.ExecuteAsync();
        Assert.Equal(filter, vm.PlanFilter);
        Assert.NotEmpty(vm.VisibleSlots);
        Assert.All(vm.VisibleSlots, slot => Assert.Equal(target.PlanId, slot.PlanId));
        Assert.Equal(target.PlanId, vm.SelectedSlot?.PlanId);
        Assert.Equal(target.SlotName, vm.SelectedSlot?.SlotName);
        vm.PlanFilter = InstrumentsViewModel.AllPlanFilter;
        await vm.RefreshSlotsCommand.ExecuteAsync();
        Assert.Equal(InstrumentsViewModel.AllPlanFilter, vm.PlanFilter);
        Assert.Contains(vm.VisibleSlots, slot => slot.PlanId == "sample");
        Assert.Contains(vm.VisibleSlots, slot => slot.PlanId == target.PlanId);
    }

    [Fact]
    public async Task Query_IDN_on_bound_slot_persists_sidecar_without_settings_schema()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hwtest-idn-vm-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var idn = new FileStationIdnStore(dir);
            var vm = CreateVm(idnStore: idn);
            await vm.RefreshSlotsCommand.ExecuteAsync();
            vm.SelectedSlot = vm.SlotOverrides.First(s =>
                s.SlotName == "DMM"
                && string.Equals(s.PlanId, "sample", StringComparison.OrdinalIgnoreCase));
            vm.SelectedVisa = null;
            vm.SelectedOpenTap = null;
            await vm.QuerySelectedIdnCommand.ExecuteAsync();

            Assert.True(vm.SelectedSlot.HasLastIdn, vm.Status);
            var stored = idn.Find(vm.SelectedSlot.PlanId, vm.SelectedSlot.SlotName);
            Assert.NotNull(stored);
            Assert.Contains("MOCK", stored.IdnSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }

    [Fact]
    public async Task Rebinding_and_reopening_never_attach_a_previous_resources_identity_to_the_new_address()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hwtest-idn-address-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FakeSettingsStore();
            var idn = new FileStationIdnStore(dir);
            var vm = CreateVm(store, idnStore: idn);
            await vm.RefreshSlotsCommand.ExecuteAsync();
            var slot = vm.SlotOverrides.First(s => s.PlanId == "sample" && s.SlotName == "DMM");
            vm.FocusProgram(slot.PlanId, slot.SlotName);
            vm.SelectedSlot = slot;
            await vm.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(slot.HasLastIdn);
            var original = slot.EffectiveResource;
            Assert.Equal(original, idn.Find(slot.PlanId, slot.SlotName)!.Resource);
            slot.OverrideResource = "MOCK::NEW-B";
            Assert.False(slot.HasLastIdn);
            Assert.Empty(slot.LastIdnSummary);
            Assert.Contains("Query *IDN?", vm.CommissionTitle);
            await vm.SaveCommand.ExecuteAsync();
            await vm.RefreshSlotsCommand.ExecuteAsync();
            var reopened = CreateVm(store, idnStore: new FileStationIdnStore(dir));
            var rebound = reopened.SlotOverrides.Single(s => s.PlanId == slot.PlanId && s.SlotName == slot.SlotName);
            Assert.Equal("MOCK::NEW-B", rebound.EffectiveResource);
            Assert.False(rebound.HasLastIdn);
            Assert.Empty(rebound.LastIdnSummary);
            reopened.SelectedSlot = rebound;
            await reopened.QuerySelectedIdnCommand.ExecuteAsync();
            Assert.True(rebound.HasLastIdn);
            Assert.Equal("MOCK::NEW-B", idn.Find(slot.PlanId, slot.SlotName)!.Resource);
            store.AppSettings.PlanSlotOverrides.Clear();
            var last = CreateVm(store, idnStore: new FileStationIdnStore(dir));
            var defaultAgain = last.SlotOverrides.Single(s => s.PlanId == slot.PlanId && s.SlotName == slot.SlotName);
            Assert.Equal(original, defaultAgain.EffectiveResource);
            Assert.False(defaultAgain.HasLastIdn);
            // The refresh also waits for the identity that opening the page forgets.
            await last.RefreshSlotsCommand.ExecuteAsync();
            Assert.Null(idn.Find(slot.PlanId, slot.SlotName));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Query_IDN_for_an_unapplied_resource_does_not_verify_an_unselected_slot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hwtest-idn-slot-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var idn = new FileStationIdnStore(dir);
            var vm = CreateVm(idnStore: idn);
            await vm.RefreshSlotsCommand.ExecuteAsync();
            await vm.RefreshVisaDiscoverCommand.ExecuteAsync();
            var slots = vm.SlotOverrides.ToList();
            Assert.True(slots.Count >= 2, $"Need two slots, got {slots.Count}. {vm.Status}");
            var selected = slots[0];
            var bound = slots[1];
            var visa = vm.DiscoveredVisa[0];
            selected.OverrideResource = "MOCK::not-queried";
            bound.OverrideResource = visa.Resource;
            vm.SelectedSlot = selected;
            vm.SelectedVisa = visa;
            await vm.QuerySelectedIdnCommand.ExecuteAsync();

            Assert.False(selected.HasLastIdn);
            Assert.False(bound.HasLastIdn, vm.Status);
            Assert.Null(idn.Find(selected.PlanId, selected.SlotName));
            Assert.Null(idn.Find(bound.PlanId, bound.SlotName));
            Assert.Contains("Not recorded", vm.Status, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }
}
