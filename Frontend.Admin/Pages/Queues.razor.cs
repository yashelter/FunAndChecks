using System.Net;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Frontend.Admin.Pages;

public partial class Queues : IAsyncDisposable
{
    [Inject] private QueuesApi QueuesApi { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private IDialogService Dialogs { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;

    /// <summary>Вкладка: archive — «Архив» (в рамках доступных предметов), иначе «Текущие».</summary>
    [SupplyParameterFromQuery(Name = "view")] public string? View { get; set; }
    private bool Archive => string.Equals(View, "archive", StringComparison.OrdinalIgnoreCase);

    private List<QueueEventDto> _queues = [];
    private bool _loading = true;
    private bool _loadFailed;
    private bool? _shownArchive;
    private bool _disposed;
    private DotNetObjectReference<Queues>? _resumeRef;
    private int _resumeWatcherId;

    protected override async Task OnParametersSetAsync()
    {
        if (_shownArchive == Archive) return;
        _shownArchive = Archive;
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed) return;
        try
        {
            _resumeRef = DotNetObjectReference.Create(this);
            _resumeWatcherId = await JS.InvokeAsync<int>("fcPwa.watchResume", _resumeRef);
        }
        catch (JSException) { }
    }

    [JSInvokable]
    public async Task OnAppResumedAsync()
    {
        if (_disposed) return;
        await LoadAsync(quiet: true);
        StateHasChanged();
    }

    private void OnTabChanged(int index) => Nav.NavigateTo(index == 1 ? "/admin/queues?view=archive" : "/admin/queues");

    private async Task LoadAsync(bool quiet = false)
    {
        if (!quiet) _loading = true;
        var archive = Archive;
        var maxAttempts = quiet ? 1 : 2;
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    var queues = archive ? await QueuesApi.GetArchiveAsync() : await QueuesApi.GetActiveAsync();
                    // Пока грузилось, могли переключить вкладку: чужой ответ не показываем.
                    if (archive == Archive)
                    {
                        _queues = queues;
                        _loadFailed = false;
                    }
                    return;
                }
                catch (ApiException ex) when (attempt < maxAttempts && ex.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    await Task.Delay(700);
                    if (_disposed || archive != Archive) return;
                }
                catch (ApiException ex)
                {
                    if (archive == Archive) _loadFailed = true;
                    Snackbar.Add(ex.Message, Severity.Error);
                    return;
                }
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private Task RefreshAsync() => LoadAsync(quiet: false);

    private Task ReloadQuietAsync() => LoadAsync(quiet: true);

    /// <summary>Новая очередь прямо со страницы очередей — та же форма, что в «Управлении».</summary>
    private async Task CreateAsync()
    {
        var dialog = await Dialogs.ShowAsync<Frontend.Admin.Dialogs.CreateQueueDialog>(Loc["Management_CreateQueue"],
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true, CloseOnEscapeKey = true });
        // Уведомление «Очередь создана» показывает сама форма; новая очередь появляется в списке.
        if (await dialog.Result is { Canceled: false }) await LoadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_resumeWatcherId > 0)
        {
            try { await JS.InvokeVoidAsync("fcPwa.unwatchResume", _resumeWatcherId); }
            catch (JSException) { }
            catch (JSDisconnectedException) { }
            _resumeWatcherId = 0;
        }
        _resumeRef?.Dispose();
    }
}
