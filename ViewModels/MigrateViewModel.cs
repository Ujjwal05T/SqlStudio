using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlStudio.Models;
using SqlStudio.Services;

namespace SqlStudio.ViewModels;

/// <summary>Pick a source database and a target (existing or new), then copy structure and data across.</summary>
public sealed partial class MigrateViewModel : ServerJobViewModel
{
    readonly IDatabaseMigrator _migrator;
    string? _pendingSourceDatabase;
    bool _targetsLoaded;

    public MigrateViewModel(
        IReadOnlyList<ConnectionProfile> profiles, ICredentialStore credentials,
        ConnectionProfile sourceProfile, string? sourceDatabase = null, IDatabaseMigrator? migrator = null)
        : base(sourceProfile, credentials)
    {
        _migrator = migrator ?? new DatabaseMigrator(credentials);
        _pendingSourceDatabase = sourceDatabase;
        Profiles = profiles.Where(p => !p.IsManaged && !p.IsPostgres).ToList();
        SourceProfile = Profiles.FirstOrDefault(p => p.Id == sourceProfile.Id);
    }

    public IReadOnlyList<ConnectionProfile> Profiles { get; }
    public ObservableCollection<string> SourceDatabases { get; } = [];
    public ObservableCollection<string> TargetDatabases { get; } = [];

    /// <summary>Set by the window's opener: refreshes the target server in the sidebar after a run.</summary>
    public Action<ConnectionProfile>? Finished { get; set; }

    [ObservableProperty] public partial ConnectionProfile? SourceProfile { get; set; }
    [ObservableProperty] public partial string? SourceDatabase { get; set; }
    [ObservableProperty] public partial ConnectionProfile? TargetProfile { get; set; }
    [ObservableProperty] public partial string? TargetDatabase { get; set; }
    [ObservableProperty] public partial bool CreateNew { get; set; }
    [ObservableProperty] public partial string NewDatabaseName { get; set; } = "";
    [ObservableProperty] public partial string Hint { get; set; } = "";

    public bool UseExisting => !CreateNew;

    partial void OnSourceProfileChanged(ConnectionProfile? value) => _ = LoadDatabasesAsync(value, source: true);
    partial void OnTargetProfileChanged(ConnectionProfile? value) => _ = LoadDatabasesAsync(value, source: false);
    partial void OnTargetDatabaseChanged(string? value) => Validate();
    partial void OnNewDatabaseNameChanged(string value) => Validate();

    partial void OnSourceDatabaseChanged(string? value)
    {
        SuggestTarget();
        Validate();
    }

    partial void OnCreateNewChanged(bool value)
    {
        OnPropertyChanged(nameof(UseExisting));
        Validate();
    }

    async Task LoadDatabasesAsync(ConnectionProfile? profile, bool source)
    {
        var list = source ? SourceDatabases : TargetDatabases;
        list.Clear();
        if (source) SourceDatabase = null;
        else
        {
            _targetsLoaded = false;
            TargetDatabase = null;
        }
        Validate();
        if (profile is null)
            return;

        try
        {
            var names = await _migrator.ListDatabasesAsync(profile, CancellationToken.None);
            if ((source ? SourceProfile : TargetProfile) != profile)
                return; // the user picked another server while this one was loading

            list.Clear();
            foreach (var name in names)
                list.Add(name);
            if (source)
            {
                SourceDatabase = names.FirstOrDefault(n => string.Equals(n, _pendingSourceDatabase, StringComparison.OrdinalIgnoreCase));
                _pendingSourceDatabase = null;
            }
            else
            {
                _targetsLoaded = true;
                SuggestTarget();
            }
            Validate();
        }
        catch (Exception ex)
        {
            Hint = $"Could not list databases on {profile.DisplayName}: {ex.Message}";
        }
    }

    /// <summary>The database with the source's name if the target server has one; otherwise offer to create it.</summary>
    void SuggestTarget()
    {
        if (!_targetsLoaded || SourceDatabase is not { } source)
            return;
        var match = TargetDatabases.FirstOrDefault(n => string.Equals(n, source, StringComparison.OrdinalIgnoreCase));
        CreateNew = match is null;
        TargetDatabase = match;
        NewDatabaseName = match is null ? source : "";
    }

    (MigrationEndpoint Source, MigrationEndpoint Target)? Endpoints() =>
        SourceProfile is { } source && TargetProfile is { } target
            ? (new(source, SourceDatabase ?? ""), new(target, (CreateNew ? NewDatabaseName : TargetDatabase ?? "").Trim()))
            : null;

    string? Problem()
    {
        if (Endpoints() is not var (source, target))
            return "Pick a source and a target server.";
        if (DatabaseMigrator.Problem(source, target) is { } problem)
            return problem;
        return CreateNew && TargetDatabases.Contains(target.Database, StringComparer.OrdinalIgnoreCase)
            ? $"A database called “{target.Database}” already exists there. Pick it from the list instead."
            : null;
    }

    void Validate()
    {
        Hint = Problem() ?? "";
        RunCommand.NotifyCanExecuteChanged();
    }

    bool CanRun() => !IsRunning && Problem() is null;

    protected override void OnRunningChanged() => RunCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanRun))]
    async Task RunAsync()
    {
        var (source, target) = Endpoints()!.Value; // taken once, so changing a picker mid-run changes nothing
        Log.Clear();
        LastRunFailed = false;

        TargetState state;
        try
        {
            state = await _migrator.GetTargetStateAsync(target, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LastRunFailed = true;
            StatusText = "Could not check the target.";
            Log.Add(new MessageLine(ex.Message, true));
            return;
        }

        var replace = state == TargetState.HasObjects;
        var where = target.Profile.HasEnvironment ? $"{target.Profile.DisplayName} ({target.Profile.EnvironmentLabel})" : target.Profile.DisplayName;
        if (replace && !await ConfirmedAsync($"Replace “{target.Database}”?",
                $"“{target.Database}” on {where} is not empty. It will be replaced by a copy of “{source.Database}” from {source.Profile.DisplayName}. " +
                "Its tables, data, users and permissions will be lost. This can't be undone.",
                "Replace database"))
            return;

        var ok = await RunStepAsync(async ct =>
        {
            await _migrator.RunAsync(source, target, replace, line => AddLog(line), ct);
            return $"Copied {source.Database} to {target.Database}.";
        }, "Migrating… large databases can take a long time.");

        if (ok && !TargetDatabases.Contains(target.Database, StringComparer.OrdinalIgnoreCase) && TargetProfile == target.Profile)
        {
            TargetDatabases.Add(target.Database);
            CreateNew = false;
            TargetDatabase = target.Database;
        }
        Finished?.Invoke(target.Profile);
    }
}
