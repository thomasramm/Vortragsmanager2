using System.Collections.ObjectModel;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class OpenInquiriesPage : ContentPage
{
    private readonly SpeakerRequestService _service;
    private readonly int? _congregation;
    private readonly int? _week;
    private bool _editing;
    private string _statusMessage = "";

    public OpenInquiriesPage(SpeakerRequestService service, int? congregation = null, int? week = null)
    {
        InitializeComponent();
        _service = service;
        _congregation = congregation;
        _week = week;
        BindingContext = this;
    }

    public ObservableCollection<PendingInquiryRow> Requests { get; } = [];
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync(string status = "")
    {
        try
        {
            var pending = await _service.GetPendingRequestsAsync();
            var requests = pending.Where(item => !_congregation.HasValue || item.CongregationId == _congregation)
                .GroupBy(item => item.RequestId)
                .Where(group => !_week.HasValue || group.Any(item => item.WeekKeys.Contains(_week.Value)))
                .Select(group => new PendingInquiryRow(group.First(), group.ToArray())).ToArray();
            Requests.Clear();
            foreach (var request in requests) Requests.Add(request);
            StatusMessage = status;
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            StatusMessage = "Anfragen konnten nicht geladen werden: " + exception.Message;
        }
    }

    private async void OnAcceptClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: PendingSpeakerRequest request })
            await EnterResponseAsync(request, accept: true);
    }

    private async void OnDeclineClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: PendingSpeakerRequest request })
            await EnterResponseAsync(request, accept: false);
    }

    private async Task EnterResponseAsync(PendingSpeakerRequest request, bool accept)
    {
        if (_editing) return;
        _editing = true;
        try
        {
            int? week = null;
            if (accept)
            {
                var labels = request.WeekKeys.Select(request.FormatWeek).ToArray();
                var selection = await DisplayActionSheetAsync("Termin für die Zusage", "Abbrechen", null, labels);
                var index = Array.IndexOf(labels, selection);
                if (index < 0) return;
                week = request.WeekKeys[index];
            }
            var title = accept ? "Zusage eintragen" : "Absage eintragen";
            var date = week.HasValue ? request.FormatWeek(week.Value) : "Alle vorgeschlagenen Termine für diesen Redner und Vortrag werden abgesagt.";
            if (!await DisplayAlertAsync(title, $"{request.SpeakerSummary}\n{date}", "Eintragen", "Abbrechen")) return;
            await _service.RespondAsync(request, accept, week);
            await LoadAsync(accept ? "Die Zusage wurde in den Plan übernommen." : "Die Absage wurde gespeichert.");
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            await DisplayAlertAsync("Antwort konnte nicht gespeichert werden", exception.Message, "OK");
            await LoadAsync();
        }
        finally { _editing = false; }
    }

    private async void OnCopyOriginalClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: PendingInquiryRow request } || !request.HasMail) return;
        await Clipboard.Default.SetTextAsync(request.Request.MailText);
        StatusMessage = "Der Anfrage-Mailtext wurde kopiert.";
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        if (!_editing) await Navigation.PopModalAsync();
    }

    protected override bool OnBackButtonPressed() => _editing || base.OnBackButtonPressed();
}

public sealed record PendingInquiryRow(PendingSpeakerRequest Request, IReadOnlyList<PendingSpeakerRequest> Candidates)
{
    public string Congregation => Request.Congregation;
    public string Details => string.Join(" · ", new[] { Request.Coordinator, Request.RequestDateLabel }.Where(text => !string.IsNullOrWhiteSpace(text)));
    public bool HasMail => !string.IsNullOrWhiteSpace(Request.MailText);
}
