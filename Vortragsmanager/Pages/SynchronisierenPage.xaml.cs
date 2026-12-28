using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Collections.ObjectModel;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class SynchronisierenPage : ContentPage
{
    private const string LastHostPreference = "LastSyncHost";
    private readonly Entry[] _hostParts = new Entry[4];
    private bool _changingHost;
    private readonly LanSyncService _sync;
    private readonly SyncConflictService _conflicts;
    private bool _opening;
    private bool _visible;
    private bool _showingResult;
    private bool _receiveDatabase;

    public SynchronisierenPage(LanSyncService sync, SyncConflictService conflicts)
    {
        InitializeComponent();
        _sync = sync;
        _conflicts = conflicts;
        _sync.IncomingSyncCompleted += (_, result) => Dispatcher.Dispatch(async () => await ShowSyncResultAsync(result));
        _sync.IncomingSyncFailed += (_, message) => Dispatcher.Dispatch(async () => await ShowSyncErrorAsync(message));
        BindingContext = this;
        InitializeHostFields();
        PairingCodeEntry.Text = LanSyncService.CreatePairingCode();
        UpdateListeningState();
    }

    private string HostAddress => string.Join(".", _hostParts.Select(part => part.Text));

    private static bool ValidPart(string value) =>
        value.Length is >= 1 and <= 3 && value.All(char.IsAsciiDigit) && byte.TryParse(value, out _);

    private void InitializeHostFields()
    {
        var saved = Preferences.Default.Get(LastHostPreference, "").Trim().Split('.');
        string[] example = ["192", "168", "1", "25"];
        for (var i = 0; i < _hostParts.Length; i++)
        {
            var index = i;
            var field = new Entry
            {
                Keyboard = Keyboard.Numeric, HorizontalTextAlignment = TextAlignment.Center,
                Placeholder = example[i], ReturnType = ReturnType.Next,
                Text = saved.Length == 4 && ValidPart(saved[i]) ? saved[i] : ""
            };
            SemanticProperties.SetDescription(field, $"WLAN-Adresse, Teil {i + 1} von 4");
            _hostParts[i] = field;
            HostFields.Add(field, 2 * i, 0);
            field.Completed += (_, _) => FocusNextPart(index);
            field.TextChanged += (_, args) => ChangeHostPart(index, args.OldTextValue ?? "", args.NewTextValue ?? "");
        }
    }

    private void FocusNextPart(int index)
    {
        if (index == 3) { RemoteCodeEntry.Focus(); return; }
        var next = _hostParts[index + 1];
        next.Focus();
        next.CursorPosition = 0;
        next.SelectionLength = next.Text?.Length ?? 0;
    }

    private void ChangeHostPart(int index, string previous, string text)
    {
        if (_changingHost) return;
        _changingHost = true;
        try
        {
            var parts = text.Trim().Split('.');
            if (parts.Length == 4 && parts.All(ValidPart))
            {
                for (var i = 0; i < 4; i++) _hostParts[i].Text = parts[i];
                FocusNextPart(3);
            }
            else if (text.EndsWith('.') || text.EndsWith(','))
            {
                _hostParts[index].Text = previous;
                if (ValidPart(previous)) FocusNextPart(index);
            }
            else if (text.Length > 0 && !ValidPart(text))
            {
                _hostParts[index].Text = previous;
                return;
            }
            else if (text.Length == 3 && index < 3) FocusNextPart(index);
            Preferences.Default.Set(LastHostPreference, HostAddress);
        }
        finally { _changingHost = false; }
    }

    public ObservableCollection<SyncConflictItem> PendingConflicts { get; } = new();
    public bool HasConflicts => PendingConflicts.Count > 0;

    internal async Task OpenAsync(INavigation navigation, bool receiveDatabase = false)
    {
        if (_opening || navigation.ModalStack.Contains(this)) return;
        _opening = true;
        try
        {
            _receiveDatabase = receiveDatabase;
            ProvideCard.IsVisible = !receiveDatabase;
            SyncInstructions.Text = receiveDatabase
                ? "Öffne auf dem Gerät mit deiner Planung im selben WLAN die Synchronisation. Wähle dort „Für Verbindung öffnen“ und verwende hier die angezeigte WLAN-Adresse und den Verbindungscode."
                : "Öffne diese Seite auf beiden Geräten im selben WLAN. Führe Schritt 1 auf einem Gerät und Schritt 2 auf dem anderen aus.";
            ConnectTitle.Text = receiveDatabase ? "Mit dem vorhandenen Gerät verbinden" : "2 · Mit einem Gerät verbinden";
            SyncButton.Text = receiveDatabase ? "Daten übernehmen" : "Jetzt abgleichen";
            StatusCard.IsVisible = false;
            ArrangeDeviceRoles();
            await navigation.PushModalAsync(this);
        }
        finally { _opening = false; }
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        if (Navigation.ModalStack.LastOrDefault() == this) await Navigation.PopModalAsync();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _visible = true;
        if (!_sync.IsListening)
        {
            var selected = LocalAddressPicker.SelectedItem as string;
            var addresses = GetLocalAddresses();
            LocalAddressPicker.ItemsSource = addresses;
            if (addresses.Count > 0)
                LocalAddressPicker.SelectedItem = selected is not null && addresses.Contains(selected) ? selected : addresses[0];
        }
        UpdateListeningState();
        await RefreshSyncProgressAsync();
        await RefreshConflictsAsync();
    }

    protected override void OnDisappearing()
    {
        _visible = false;
        base.OnDisappearing();
    }

    private void OnDeviceRolesSizeChanged(object? sender, EventArgs e) => ArrangeDeviceRoles();

    private void ArrangeDeviceRoles()
    {
        if (ConnectCard is null) return;
        var wide = !_receiveDatabase && DeviceRoles.Width >= 660;
        DeviceRoles.ColumnDefinitions[1].Width = wide ? GridLength.Star : new GridLength(0);
        DeviceRoles.ColumnSpacing = wide ? 14 : 0;
        Grid.SetRow(ConnectCard, wide || _receiveDatabase ? 0 : 1);
        Grid.SetColumn(ConnectCard, wide ? 1 : 0);
    }

    private void OnNewCodeClicked(object? sender, EventArgs e) => PairingCodeEntry.Text = LanSyncService.CreatePairingCode();

    private async void OnListenClicked(object? sender, EventArgs e)
    {
        try
        {
            if (LocalAddressPicker.SelectedItem is not string address)
                throw new InvalidOperationException("Verbinde zuerst das Gerät mit einem privaten WLAN.");
            await _sync.StartListeningAsync(IPAddress.Parse(address), PairingCodeEntry.Text ?? "");
            UpdateListeningState();
        }
        catch (Exception exception) when (exception is ArgumentException or SocketException or InvalidOperationException)
        {
            await DisplayAlertAsync("Verbindung konnte nicht geöffnet werden", exception.Message, "OK");
        }
    }

    private async void OnStopClicked(object? sender, EventArgs e)
    {
        await _sync.StopListeningAsync();
        UpdateListeningState();
    }

    private void OnRemoteCodeChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is Entry entry && e.NewTextValue is { } text)
        {
            var upper = text.ToUpperInvariant();
            if (upper != text) entry.Text = upper;
        }
    }

    private async void OnSyncClicked(object? sender, EventArgs e)
    {
        SyncButton.IsEnabled = false;
        try
        {
            SetStatus("Abgleich läuft", "Die Geräte tauschen Änderungen aus …", "Accent");
            if (!_hostParts.All(part => ValidPart(part.Text ?? "")))
                throw new ArgumentException("Gib alle vier Teile der WLAN-Adresse als Zahlen von 0 bis 255 ein.");
            var host = string.Join(".", _hostParts.Select(part => byte.Parse(part.Text!).ToString()));
            var result = await _sync.ConnectAndSyncAsync(host, RemoteCodeEntry.Text ?? "");
            await ShowSyncResultAsync(result);
            if (_receiveDatabase && result.Transfer == DatabaseTransfer.Received && Navigation.ModalStack.LastOrDefault() == this)
                await Navigation.PopModalAsync();
        }
        catch (OperationCanceledException)
        {
            await ShowSyncErrorAsync("Das andere Gerät hat nicht rechtzeitig geantwortet. Prüfe die Adresse und ob die Verbindung dort geöffnet ist.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or SocketException
            or CryptographicException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or System.Text.Json.JsonException)
        {
            await ShowSyncErrorAsync(exception.Message);
        }
        finally { SyncButton.IsEnabled = true; }
    }

    private async Task ShowSyncResultAsync(LanSyncResult result)
    {
        await RefreshSyncProgressAsync();
        var conflictLoadError = await RefreshConflictsAsync();
        var localConflicts = conflictLoadError is null ? PendingConflicts.Count : result.OpenConflicts;
        var title = localConflicts > 0 || result.RemoteOpenConflicts is > 0
            ? "Abgleich mit Konflikten" : "Abgleich erfolgreich";
        var details = result.Transfer switch
        {
            DatabaseTransfer.Received => "Die vollständige Datenbank wurde auf diesem Gerät übernommen.",
            DatabaseTransfer.Sent => "Das andere Gerät hat die vollständige Datenbank übernommen.",
            _ => result.Applied switch
            {
                0 => "Auf diesem Gerät wurden keine neuen Änderungen übernommen.",
                1 => "Auf diesem Gerät wurde eine Änderung übernommen.",
                _ => $"Auf diesem Gerät wurden {result.Applied} Änderungen übernommen."
            }
        };

        if (localConflicts > 0)
        {
            details += localConflicts == 1
                ? "\nEin Konflikt wartet unter „Offene Entscheidungen“ auf deine Prüfung."
                : $"\n{localConflicts} Konflikte warten unter „Offene Entscheidungen“ auf deine Prüfung.";
        }
        if (result.RemoteOpenConflicts is > 0)
            details += $"\nOffene Konflikte auf dem anderen Gerät: {result.RemoteOpenConflicts}.";
        if (conflictLoadError is not null)
            details += $"\nDie Konfliktliste konnte nicht geladen werden: {conflictLoadError}";

        var hasConflicts = localConflicts > 0 || result.RemoteOpenConflicts is > 0;
        SetStatus(title, details, hasConflicts || conflictLoadError is not null ? "Warning" : "Success");
        await ShowResultDialogAsync(title, details, localConflicts > 0 && HasConflicts);
    }

    private async Task ShowSyncErrorAsync(string message)
    {
        await RefreshSyncProgressAsync();
        const string title = "Abgleich fehlgeschlagen";
        SetStatus(title, message, "Error");
        await ShowResultDialogAsync(title, message);
    }

    private async Task RefreshSyncProgressAsync()
    {
        try
        {
            var progress = await _sync.GetLocalSyncProgressAsync();
            LastSyncValue.Text = progress.HasDatabase ? SyncProgressText.LastSync(progress) : "Noch keine Datenbank. Beim Abgleich kann dieses Gerät die vollständige Datenbank vom anderen Gerät übernehmen.";
            LocalChangesValue.IsVisible = progress.HasDatabase;
            LocalChangesValue.Text = SyncProgressText.Pending(progress);
            LocalChangesValue.TextColor = (Color)Application.Current!.Resources[progress.PendingLocalChanges > 0 ? "Warning" : "TextSecondary"];
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            LastSyncValue.Text = "Abgleichstatus konnte nicht gelesen werden.";
            LocalChangesValue.IsVisible = false;
        }
    }

    private void SetStatus(string title, string details, string accent)
    {
        var color = (Color)Application.Current!.Resources[accent];
        StatusTitle.Text = title;
        StatusTitle.TextColor = color;
        StatusDetails.Text = details;
        StatusCard.Stroke = new SolidColorBrush(color);
        StatusCard.IsVisible = true;
    }

    private async Task ShowResultDialogAsync(string title, string details, bool canReview = false)
    {
        if (!_visible || _showingResult) return;
        _showingResult = true;
        try
        {
            if (canReview)
            {
                if (await DisplayAlertAsync(title, details, "Konflikte prüfen", "Schließen"))
                    await SyncScrollView.ScrollToAsync(ConflictSection, ScrollToPosition.Start, animated: true);
            }
            else
            {
                await DisplayAlertAsync(title, details, "OK");
            }
        }
        finally { _showingResult = false; }
    }

    private async void OnCopyCodeClicked(object? sender, EventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(PairingCodeEntry.Text)) await Clipboard.Default.SetTextAsync(PairingCodeEntry.Text);
    }

    private async Task<string?> RefreshConflictsAsync()
    {
        try
        {
            var conflicts = await _conflicts.GetPendingAsync();
            PendingConflicts.Clear();
            foreach (var conflict in conflicts) PendingConflicts.Add(conflict);
            OnPropertyChanged(nameof(HasConflicts));
            return null;
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            return exception.Message;
        }
    }

    private async void OnKeepLocalClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: SyncConflictItem conflict }) return;
        await ResolveConflictAsync(conflict, useIncoming: false);
    }

    private async void OnUseIncomingClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: SyncConflictItem conflict }) return;
        if (conflict.IsPlanningEdit)
        {
            await ResolveConflictAsync(conflict, useIncoming: true);
            return;
        }
        var confirmed = await DisplayAlertAsync("Eingehenden Stand übernehmen?", "Die betroffenen Daten auf diesem Gerät werden durch den eingehenden Stand ersetzt. Bei einem eigenen Termin kann das auch den Wochenplan mit Ereignissen ersetzen. Diese Wahl wird anschließend an das andere Gerät übertragen.", "Übernehmen", "Abbrechen");
        if (confirmed) await ResolveConflictAsync(conflict, useIncoming: true);
    }

    private async Task ResolveConflictAsync(SyncConflictItem conflict, bool useIncoming)
    {
        try
        {
            await _conflicts.ResolveAsync(conflict.ConflictId, useIncoming);
            await RefreshSyncProgressAsync();
            var warning = await RefreshConflictsAsync();
            var details = conflict.IsPlanningEdit
                ? (useIncoming ? "Die Planungsänderung wurde nach erneuter Prüfung auf diesem Gerät übernommen." : "Der Planungsstand dieses Geräts wurde beibehalten.")
                : useIncoming ? "Der eingehende Stand wurde übernommen und für den nächsten Abgleich vorgemerkt."
                : "Der Stand dieses Geräts bleibt erhalten und wird beim nächsten Abgleich weitergegeben.";
            SetStatus("Entscheidung gespeichert", warning is null ? details : $"{details}\nDie Konfliktliste konnte nicht geladen werden: {warning}",
                warning is not null || HasConflicts ? "Warning" : "Success");
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or InvalidDataException)
        {
            await DisplayAlertAsync("Konflikt konnte nicht aufgelöst werden", exception.Message, "OK");
        }
    }

    private void UpdateListeningState()
    {
        ListenButton.IsVisible = !_sync.IsListening;
        StopButton.IsVisible = _sync.IsListening;
        NewCodeButton.IsEnabled = !_sync.IsListening;
        ListenerStatus.IsVisible = _sync.IsListening;
        ListenerStatus.Text = $"Dieses Gerät ist für weitere Verbindungen auf Port {LanSyncService.DefaultPort} erreichbar.";
    }

    private static List<string> GetLocalAddresses()
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address)
                .Where(LanSyncService.IsPrivateLanAddress)
                .Distinct()
                .Select(address => address.ToString())
                .ToArray();
            return addresses.Length == 0 ? [] : addresses.ToList();
        }
        catch (NetworkInformationException) { return []; }
    }
}
