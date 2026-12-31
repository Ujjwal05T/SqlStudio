using System.Data.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.SqlClient;
using Npgsql;
using SqlStudio.Models;
using SqlStudio.Services;

namespace SqlStudio.ViewModels;

public sealed record AuthChoice(AuthMode Mode, string Label);

public sealed record EngineChoice(DatabaseEngine Value, string Label);

public sealed record EnvironmentChoice(ServerEnvironment Value, string Label);

public sealed partial class ConnectionEditorViewModel : ViewModelBase
{
    readonly ICredentialStore _credentials;
    readonly Guid _id;
    readonly bool _isNew;

    public ConnectionEditorViewModel(ConnectionProfile? existing, ICredentialStore credentials)
    {
        _credentials = credentials;
        var p = existing ?? new ConnectionProfile();
        _isNew = existing is null;
        _id = p.Id;
        Name = p.Name;
        Server = p.Server;
        SelectedEngine = EngineChoices.First(c => c.Value == p.Engine);
        SelectedAuth = AuthChoices.First(c => c.Mode == p.Auth);
        Username = p.Username;
        DefaultDatabase = p.DefaultDatabase ?? "";
        Encrypt = p.Encrypt;
        TrustServerCertificate = p.TrustServerCertificate;
        SelectedEnvironment = EnvironmentChoices.First(c => c.Value == p.Environment);
    }

    public IReadOnlyList<EngineChoice> EngineChoices { get; } =
    [
        new(DatabaseEngine.SqlServer, "SQL Server"),
        new(DatabaseEngine.PostgreSql, "PostgreSQL"),
    ];

    bool IsPostgres => SelectedEngine.Value == DatabaseEngine.PostgreSql;
    public bool ShowAuth => !IsPostgres; // PostgreSQL is username and password only
    public string ServerPlaceholder => IsPostgres ? "myserver.example.com:5432" : "myserver.example.com,1433";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAuth), nameof(ShowPassword), nameof(ServerPlaceholder))]
    public partial EngineChoice SelectedEngine { get; set; }

    public IReadOnlyList<AuthChoice> AuthChoices { get; } =
    [
        new(AuthMode.SqlLogin, "SQL Server login"),
        new(AuthMode.EntraInteractive, "Microsoft Entra ID (browser sign-in)"),
    ];

    public IReadOnlyList<EnvironmentChoice> EnvironmentChoices { get; } =
    [
        new(ServerEnvironment.None, "Not set"),
        new(ServerEnvironment.Development, "Development"),
        new(ServerEnvironment.Staging, "Staging"),
        new(ServerEnvironment.Production, "Production"),
    ];

    public string Heading => _isNew ? "Add a server" : "Edit server";
    public string PasswordHint => _isNew ? "Password" : "Password (leave blank to keep the saved one)";

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSave))] public partial string Server { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowPassword))] public partial AuthChoice SelectedAuth { get; set; }
    [ObservableProperty] public partial string Username { get; set; }
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string DefaultDatabase { get; set; }
    [ObservableProperty] public partial bool Encrypt { get; set; }
    [ObservableProperty] public partial bool TrustServerCertificate { get; set; }
    [ObservableProperty] public partial EnvironmentChoice SelectedEnvironment { get; set; }
    [ObservableProperty] public partial string TestResult { get; set; } = "";
    [ObservableProperty] public partial bool TestSucceeded { get; set; }
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(TestCommand))] public partial bool IsTesting { get; set; }

    public bool ShowPassword => IsPostgres || SelectedAuth.Mode == AuthMode.SqlLogin;
    public bool CanSave => !string.IsNullOrWhiteSpace(Server);

    public ConnectionProfile ToProfile() => new()
    {
        Id = _id,
        Name = Name.Trim(),
        Server = Server.Trim(),
        Engine = SelectedEngine.Value,
        Auth = IsPostgres ? AuthMode.SqlLogin : SelectedAuth.Mode,
        Username = Username.Trim(),
        DefaultDatabase = string.IsNullOrWhiteSpace(DefaultDatabase) ? null : DefaultDatabase.Trim(),
        Encrypt = Encrypt,
        TrustServerCertificate = TrustServerCertificate,
        Environment = SelectedEnvironment.Value,
    };

    bool CanTest() => !IsTesting && CanSave;

    [RelayCommand(CanExecute = nameof(CanTest))]
    async Task TestAsync()
    {
        IsTesting = true;
        TestResult = "Testing…";
        TestSucceeded = false;
        try
        {
            var profile = ToProfile();
            DirectConnectionGate.Require(profile, _credentials);
            var password = Password.Length > 0 ? Password : await Task.Run(() => _credentials.Get(_id));
            await using DbConnection connection = profile.IsPostgres
                ? new NpgsqlConnection(PostgresDb.BuildConnectionString(profile, password))
                : new SqlConnection(ConnectionFactory.BuildConnectionString(profile, password));
            await connection.OpenAsync();
            TestResult = $"Connected to {(profile.IsPostgres ? "PostgreSQL" : "SQL Server")} {connection.ServerVersion}";
            TestSucceeded = true;
        }
        catch (Exception ex)
        {
            TestResult = $"Couldn't connect. {ex.Message}";
        }
        finally
        {
            IsTesting = false;
        }
    }
}
