using System.Diagnostics.CodeAnalysis;

namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private int _formulaCaret;

    /// Raised after a persisted theme change so the exe can map System/Light/Dark to ThemeVariant.
    public event Action<string>? ThemePreferenceChanged;

    private AuthoringPreferences Prefs { get => _preferences?.Current ?? field; } = new();

    public IReadOnlyList<string> ThemeOptions => AuthoringThemePreference.Options;

    public bool PreferencesReadOnly => _preferences?.IsReadOnly == true;

    public bool PreferencesEditable => !PreferencesReadOnly;

    public bool PackageDownloadSettingsEditable => PreferencesEditable && !OperationBusy;

    public bool DownloadRequiredPackages
    {
        get => Prefs.DownloadRequiredPackages;
        set
        {
            if (!PackageDownloadSettingsEditable || Prefs.DownloadRequiredPackages == value) return;
            Prefs.DownloadRequiredPackages = value;
            PersistPreferences();
            OnPropertyChanged();
        }
    }

    [AllowNull]
    public string PackageRepositoryUrl
    {
        get => field ?? Prefs.PackageRepositoryUrl;
        set
        {
            if (!PackageDownloadSettingsEditable || value == PackageRepositoryUrl) return;
            var edited = value?.Trim() ?? string.Empty;
            try
            {
                _ = AuthoringPackageDownloads.RepositoryUri(edited);
                field = null;
                Prefs.PackageRepositoryUrl = edited;
                PersistPreferences();
            }
            catch (AuthoringWorkspaceException)
            {
                // Retain a rejected edit for correction, but never persist URL credentials
                // or accidentally use the previously saved source for this operation.
                field = edited;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(PackageRepositoryError));
            OnPropertyChanged(nameof(PackageRequirementsText));
        }
    }

    public string? PackageRepositoryError
    {
        get
        {
            try { _ = AuthoringPackageDownloads.RepositoryUri(PackageRepositoryUrl); return null; }
            catch (AuthoringWorkspaceException error) { return error.Message; }
        }
    }

    public string ThemePreference
    {
        get => AuthoringThemePreference.Normalize(Prefs.ThemePreference);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var theme = AuthoringThemePreference.Normalize(value);
            if (PreferencesReadOnly || string.Equals(Prefs.ThemePreference, theme, StringComparison.Ordinal))
            {
                return;
            }

            Prefs.ThemePreference = theme;
            PersistPreferences();
            OnPropertyChanged();
            ThemePreferenceChanged?.Invoke(theme);
        }
    }

    public string OpenTapHomeOverride
    {
        get => Prefs.OpenTapHomeOverride ?? string.Empty;
        set
        {
            var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (PreferencesReadOnly || string.Equals(Prefs.OpenTapHomeOverride, trimmed, StringComparison.Ordinal))
            {
                return;
            }

            Prefs.OpenTapHomeOverride = trimmed;
            RefreshPackPreview();
            PersistPreferences();
            OnPropertyChanged();
            OnPropertyChanged(nameof(NewInstrumentAvailabilityText));
            OnPropertyChanged(nameof(CanAddInstrumentSlot));
            OnPropertyChanged(nameof(HardwareRows));
            OnPropertyChanged(nameof(SelectedHardwareRows));
            OnPropertyChanged(nameof(HardwareEditTypeGuidance));
            OnPropertyChanged(nameof(NewInstrumentTypeGuidance));
        }
    }

    public bool ShowRawStepXml
    {
        get => Prefs.ShowRawStepXml;
        set
        {
            if (PreferencesReadOnly || Prefs.ShowRawStepXml == value)
            {
                return;
            }

            Prefs.ShowRawStepXml = value;
            PersistPreferences();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRawStepEditor));
        }
    }

    public bool HasRawStepEditor => HasRawStep && ShowRawStepXml;

    public string LastWorkspacePath => Prefs.LastWorkspace ?? string.Empty;

    public bool CanOfferLastWorkspace
        => Workspace is null
           && !string.IsNullOrWhiteSpace(Prefs.LastWorkspace)
           && Directory.Exists(Prefs.LastWorkspace)
           && File.Exists(Path.Combine(Prefs.LastWorkspace, AuthoringWorkspaceLoader.ManifestFileName));

    public IReadOnlyList<FormulaCatalog.Item> FormulaPrefixCompletions
    {
        get
        {
            if (!HasFormula)
            {
                return [];
            }

            var ident = FormulaCatalog.IdentAt(FormulaSource, _formulaCaret).Text;
            return string.IsNullOrEmpty(ident)
                ? []
                : FormulaCatalog.CompletionsFor(ident, ChannelKeys);
        }
    }

    public bool HasFormulaPrefixCompletions => FormulaPrefixCompletions.Count > 0;

    public bool ShowCatalogFormulaCompletions => HasFormula && !HasFormulaPrefixCompletions;

    public void RefreshFormulaCompletions(int caret)
    {
        _formulaCaret = Math.Max(0, caret);
        OnPropertyChanged(nameof(FormulaPrefixCompletions));
        OnPropertyChanged(nameof(HasFormulaPrefixCompletions));
        OnPropertyChanged(nameof(ShowCatalogFormulaCompletions));
    }

    public void OpenLastWorkspace()
    {
        if (!CanOfferLastWorkspace)
        {
            return;
        }

        Open(Prefs.LastWorkspace!);
    }

    public InstrumentRef? SelectedInstrument
    {
        get => Instruments.FirstOrDefault(instrument =>
            string.Equals(instrument.SlotName, SelectedInstrumentSlot, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is null
                || string.Equals(SelectedInstrumentSlot, value.SlotName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            SelectedInstrumentSlot = value.SlotName;
        }
    }

    internal BootstrapOptions ResolveBootstrapOptions(BootstrapOptions? options)
    {
        var home = options?.HomeDirectory;
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Prefs.OpenTapHomeOverride;
        }

        return new BootstrapOptions
        {
            HomeDirectory = string.IsNullOrWhiteSpace(home) ? null : home,
            InstrumentComponentsPackagePath = options?.InstrumentComponentsPackagePath,
            TuiPackagePath = options?.TuiPackagePath,
            OfflinePackagePath = options?.OfflinePackagePath,
            Offline = options?.Offline ?? !DownloadRequiredPackages,
            PackageRepositoryUrl = options?.PackageRepositoryUrl ?? PackageRepositoryUrl,
            Progress = options?.Progress,
            CancellationToken = options?.CancellationToken ?? default,
            OfflinePackageSnapshot = options?.OfflinePackageSnapshot,
        };
    }

    private void RememberLastWorkspace(string root)
    {
        var full = Path.GetFullPath(root);
        if (string.Equals(Prefs.LastWorkspace, full, StringComparison.OrdinalIgnoreCase))
        {
            OnPropertyChanged(nameof(LastWorkspacePath));
            OnPropertyChanged(nameof(CanOfferLastWorkspace));
            return;
        }

        if (!PreferencesReadOnly)
        {
            Prefs.LastWorkspace = full;
            PersistPreferences();
        }
        OnPropertyChanged(nameof(LastWorkspacePath));
        OnPropertyChanged(nameof(CanOfferLastWorkspace));
    }

    private void PersistPreferences()
    {
        if (_preferences is null || _preferences.IsReadOnly)
        {
            return;
        }

        try
        {
            _preferences.Save();
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
        }
    }
}
