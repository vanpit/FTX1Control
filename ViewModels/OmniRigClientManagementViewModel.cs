using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed record OmniRigActiveClientItem(Guid EntryId, string Protocol, string ProcessName, int? ProcessId, string ExecutablePath,
    DateTime StartedUtc, int SessionCount, string Rigs, string Reservations, DateTime LastActivityUtc,
    int Priority, string Permissions);

public sealed record OmniRigClientProfileItem(string? Path, string Name);

public sealed partial class OmniRigClientManagementViewModel : ViewModelBase, IDisposable
{
    private readonly RadioSession _radio;
    private readonly OmniRigClientProfilesStore _store;
    private OmniRigClientProfiles _profiles;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _refreshing;

    [ObservableProperty] private OmniRigActiveClientItem? _selectedActiveClient;
    [ObservableProperty] private OmniRigClientProfileItem? _selectedClientProfile;
    [ObservableProperty] private string _clientProfileName = "";
    [ObservableProperty] private int _clientProfilePriority;
    [ObservableProperty] private bool _clientCanTune;
    [ObservableProperty] private bool _clientCanChangeMode;
    [ObservableProperty] private bool _clientCanChangeRouting;
    [ObservableProperty] private bool _clientCanControlPtt;
    [ObservableProperty] private string _clientProfilesError = "";
    [ObservableProperty] private bool _hasBlockingClients;

    internal OmniRigClientManagementViewModel(RadioSession radio, OmniRigClientProfilesStore store,
        OmniRigClientProfiles profiles, string initialError)
    {
        _radio = radio;
        _store = store;
        _profiles = profiles;
        _clientProfilesError = initialError;
        RebuildProfiles(null);
        _timer.Tick += (_, _) => Refresh();
    }

    private static string FormatList(IEnumerable<string> values)
    {
        var result = string.Join(", ", values);
        return result.Length == 0 ? (LanguageService.IsEnglish ? "None" : "Brak") : result;
    }

    public ObservableCollection<OmniRigActiveClientItem> ActiveClients { get; } = new();
    public ObservableCollection<OmniRigClientProfileItem> ClientProfiles { get; } = new();
    public bool CanRemoveClientProfile => SelectedClientProfile?.Path is { } path
        && _profiles.Applications.Any(item =>
            string.Equals(item.ExecutablePath, path, StringComparison.OrdinalIgnoreCase));

    partial void OnSelectedActiveClientChanged(OmniRigActiveClientItem? value)
    {
        if (!_refreshing && value is not null)
            SelectActiveClientProfile(value);
    }

    partial void OnSelectedClientProfileChanged(OmniRigClientProfileItem? value)
    {
        OnPropertyChanged(nameof(CanRemoveClientProfile));
        if (value is null) return;
        var profile = value.Path is null ? _profiles.Fallback : _profiles.Resolve(value.Path);
        ClientProfileName = profile.DisplayName;
        ClientProfilePriority = profile.Priority;
        ClientCanTune = profile.CanTuneFrequency;
        ClientCanChangeMode = profile.CanChangeMode;
        ClientCanChangeRouting = profile.CanChangeRouting;
        ClientCanControlPtt = profile.CanControlPtt;
    }

    [RelayCommand]
    private void EditActiveClient()
    {
        if (SelectedActiveClient is not { } client) return;
        SelectActiveClientProfile(client);
    }

    private void SelectActiveClientProfile(OmniRigActiveClientItem client)
    {
        if (string.IsNullOrEmpty(client.ExecutablePath))
        {
            SelectedClientProfile = ClientProfiles[0];
            return;
        }
        var existing = ClientProfiles.FirstOrDefault(item =>
            string.Equals(item.Path, client.ExecutablePath, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new(client.ExecutablePath, client.ProcessName);
            ClientProfiles.Add(existing);
        }
        SelectedClientProfile = existing;
        if (!_profiles.Applications.Any(item =>
            string.Equals(item.ExecutablePath, client.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
            ClientProfileName = client.ProcessName;
    }

    [RelayCommand]
    private void SaveClientProfile()
    {
        if (SelectedClientProfile is not { } selected) return;
        var profile = new OmniRigClientProfile(ClientProfileName, ClientProfilePriority, ClientCanTune,
            ClientCanChangeMode, ClientCanChangeRouting, ClientCanControlPtt);
        var applications = _profiles.Applications.Where(item =>
            !string.Equals(item.ExecutablePath, selected.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected.Path is not null) applications.Add(new(selected.Path, profile));
        var next = new OmniRigClientProfiles(selected.Path is null ? profile : _profiles.Fallback, applications.ToArray());
        PersistProfiles(next, selected.Path);
    }

    internal void AddClientProfile(string executablePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                throw new InvalidDataException("A client executable path is required.");
            var normalizedPath = Path.GetFullPath(executablePath);
            if (!string.Equals(Path.GetExtension(normalizedPath), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A client profile must reference an .exe file.");
            if (!File.Exists(normalizedPath))
                throw new FileNotFoundException("The selected client executable does not exist.", normalizedPath);

            if (_profiles.Applications.Any(item =>
                string.Equals(item.ExecutablePath, normalizedPath, StringComparison.OrdinalIgnoreCase)))
            {
                RebuildProfiles(normalizedPath);
                ClientProfilesError = LanguageService.IsEnglish
                    ? "A profile for this application already exists."
                    : "Profil dla tej aplikacji już istnieje.";
                return;
            }

            var profile = _profiles.Fallback with
            {
                DisplayName = Path.GetFileNameWithoutExtension(normalizedPath)
            };
            var applications = _profiles.Applications
                .Append(new OmniRigExecutableProfile(normalizedPath, profile)).ToArray();
            PersistProfiles(new(_profiles.Fallback, applications), normalizedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException or InvalidDataException or AggregateException
            or ArgumentException or NotSupportedException)
        {
            Trace.TraceError($"Unable to add an OmniRig client profile: {exception}");
            ClientProfilesError = exception.Message;
        }
    }

    internal void RemoveSelectedClientProfile()
    {
        if (!CanRemoveClientProfile || SelectedClientProfile?.Path is not { } selectedPath)
            return;
        var applications = _profiles.Applications.Where(item =>
            !string.Equals(item.ExecutablePath, selectedPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        PersistProfiles(new(_profiles.Fallback, applications), null);
    }

    private void PersistProfiles(OmniRigClientProfiles profiles, string? selectedPath)
    {
        try
        {
            _store.Save(profiles);
            _profiles = _store.Load();
            _radio.UpdateOmniRigClientProfiles(_profiles);
            ClientProfilesError = "";
            RebuildProfiles(selectedPath);
            Refresh();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException or InvalidDataException or AggregateException)
        {
            Trace.TraceError($"Unable to save OmniRig client profiles: {exception}");
            ClientProfilesError = exception.Message;
        }
    }

    private void RebuildProfiles(string? selectedPath)
    {
        ClientProfiles.Clear();
        ClientProfiles.Add(new(null, _profiles.Fallback.DisplayName));
        foreach (var item in _profiles.Applications.OrderBy(item => item.Profile.DisplayName))
            ClientProfiles.Add(new(item.ExecutablePath, item.Profile.DisplayName));
        SelectedClientProfile = ClientProfiles.First(item =>
            string.Equals(item.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
    }

    internal void Start()
    {
        Refresh();
        _timer.Start();
    }

    internal void Stop() => _timer.Stop();

    internal void UpdateProfiles(OmniRigClientProfiles profiles)
    {
        var selectedPath = SelectedClientProfile?.Path;
        _profiles = profiles;
        RebuildProfiles(selectedPath);
        Refresh();
    }

    private void Refresh()
    {
        HasBlockingClients = _radio.GetBlockingOmniRigSessions(recordDiagnostic: false).Length != 0;
        var selected = SelectedActiveClient;
        var reservations = _radio.GetOmniRigReservations();
        var clients = _radio.GetOmniRigClients().Select(item => new OmniRigActiveClientItem(
            item.CallerId, "OmniRig", item.Process.Identity.ProcessName, item.Process.Identity.ProcessId, item.Process.Identity.ExecutablePath,
            item.Process.Identity.CreationTimeUtc, item.Process.Sessions.Length,
            string.Join(", ", new[] { item.Process.Rig1 ? "RIG1" : null, item.Process.Rig2 ? "RIG2" : null }
                .Where(rig => rig is not null)),
            FormatList(reservations.Where(reservation => reservation.Owner == item.CallerId)
                .Select(reservation => reservation.Resource)),
            item.Process.LastActivityUtc.ToLocalTime(), item.Profile.Priority,
            FormatList(new[] { item.Profile.CanTuneFrequency ? "FREQ" : null,
                item.Profile.CanChangeMode ? "MODE" : null, item.Profile.CanChangeRouting ? "VFO/SPLIT" : null,
                item.Profile.CanControlPtt ? "PTT" : null }.OfType<string>()))).ToList();
        foreach (var unknown in _radio.GetOmniRigUnknownClients())
        {
            var profile = _profiles.Fallback;
            clients.Add(new(unknown.CallerId, "OmniRig",
                LanguageService.IsEnglish ? "Unknown client" : "Nieznany klient", null, "",
                DateTime.MinValue, 1, string.Join(", ", new[] { unknown.Rig1 ? "RIG1" : null, unknown.Rig2 ? "RIG2" : null }
                    .Where(rig => rig is not null)),
                FormatList(reservations.Where(reservation => reservation.Owner == unknown.CallerId)
                    .Select(reservation => reservation.Resource)),
                unknown.LastActivityUtc.ToLocalTime(), profile.Priority,
                FormatList(new[] { profile.CanTuneFrequency ? "FREQ" : null,
                    profile.CanChangeMode ? "MODE" : null, profile.CanChangeRouting ? "VFO/SPLIT" : null,
                    profile.CanControlPtt ? "PTT" : null }.OfType<string>())));
        }
        _refreshing = true;
        try
        {
            ActiveClients.Clear();
            foreach (var client in clients) ActiveClients.Add(client);
            SelectedActiveClient = clients.FirstOrDefault(client =>
                selected is not null && client.EntryId == selected.EntryId);
        }
        finally { _refreshing = false; }
    }

    public void Dispose() => _timer.Stop();
}
