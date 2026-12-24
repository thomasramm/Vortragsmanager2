namespace Vortragsmanager.Maui;

public sealed class AppSettings
{
    private const string EnabledKey = "MeetingDutiesEnabled";
    private const string ShowInPlanKey = "MeetingDutiesInPlan";
    private const string ShowAbsencesKey = "AbsencesInPlan";
    private const string SyncEnabledKey = "LanSyncEnabled";

    private bool _demo;
    private bool _demoShowsDuties;
    private bool _demoShowsAbsences;

    internal bool ConfiguredMeetingDuties => Preferences.Default.Get(EnabledKey, false);
    public bool MeetingDutiesEnabled => _demo || ConfiguredMeetingDuties;
    public bool ShowDutiesInPlan => _demo ? _demoShowsDuties : MeetingDutiesEnabled && Preferences.Default.Get(ShowInPlanKey, false);
    public bool ShowAbsencesInPlan => _demo ? _demoShowsAbsences : Preferences.Default.Get(ShowAbsencesKey, false);
    public bool SyncEnabled => Preferences.Default.Get(SyncEnabledKey, true);
    internal bool AutomaticBackupsEnabled
    {
        get => Preferences.Default.Get(nameof(AutomaticBackupsEnabled), true);
        set => Preferences.Default.Set(nameof(AutomaticBackupsEnabled), value);
    }

    public int CatalogUpdateDays => Preferences.Default.Get("CatalogUpdateDays", 0);
    public event EventHandler? Changed;

    internal void SetDemoMode(bool demo)
    {
        if (_demo == demo) return;
        _demo = demo;
        _demoShowsDuties = _demoShowsAbsences = demo;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetProgrammeOptions(bool dutiesEnabled, bool syncEnabled, int catalogUpdateDays)
    {
        Preferences.Default.Set(EnabledKey, dutiesEnabled);
        Preferences.Default.Set(SyncEnabledKey, syncEnabled);
        Preferences.Default.Set("CatalogUpdateDays", catalogUpdateDays);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetPlanDisplay(bool? showDuties = null, bool? showAbsences = null)
    {
        if (_demo)
        {
            if (showDuties.HasValue) _demoShowsDuties = showDuties.Value;
            if (showAbsences.HasValue) _demoShowsAbsences = showAbsences.Value;
            return;
        }
        if (showDuties.HasValue) Preferences.Default.Set(ShowInPlanKey, showDuties.Value);
        if (showAbsences.HasValue) Preferences.Default.Set(ShowAbsencesKey, showAbsences.Value);
    }
}
