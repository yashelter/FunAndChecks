using Frontend.Admin.Mobile;
using Frontend.Shared.Community;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Frontend.Admin.Layout;

public partial class AdminLayout : IAsyncDisposable
{
    private readonly MobileWorkspaceState _mobileState = new();
    private WorkspaceShell? _shell;
    private DotNetObjectReference<AdminLayout>? _selfRef;
    private bool _isMobileViewport;
    private bool _watchingViewport;

    private bool IsMobileAltActive => Appearance.MobileAdminWorkspace && _isMobileViewport;

    private string? MobileTitle => _mobileState.ActivePane.Kind switch
    {
        MobilePaneKind.Queue => string.IsNullOrWhiteSpace(_mobileState.ActiveQueueName)
            ? CommunityText.T("Очереди", "Queues")
            : _mobileState.ActiveQueueName,
        MobilePaneKind.Student => _mobileState.FindSession(_mobileState.ActivePane.StudentId)?.ShortName
            ?? CommunityText.T("Проверка", "Review"),
        MobilePaneKind.Chats => CommunityText.T("Чаты", "Chats"),
        _ => null,
    };

    private string? MobileSubtitle => _mobileState.ActivePane.Kind switch
    {
        MobilePaneKind.Queue => _mobileState.OpenStudents.Count > 0
            ? CommunityText.T($"Открыто под-окон: {_mobileState.OpenStudents.Count}", $"Open windows: {_mobileState.OpenStudents.Count}")
            : CommunityText.T("Выберите студента на проверку", "Select a student to review"),
        MobilePaneKind.Student => _mobileState.FindSession(_mobileState.ActivePane.StudentId) is { } s
            ? $"{s.GroupName} · {s.AcceptedCount}/{s.TotalTaskCount}"
            : null,
        MobilePaneKind.Chats => CommunityText.T("Тап по студенту в доке = ⚡ задачи", "Tap a student in dock = ⚡ tasks"),
        _ => null,
    };

    private RenderFragment<RenderFragment> MobileWrapper => hubContent => builder =>
    {
        builder.OpenComponent<MobileAdminWorkspace>(0);
        builder.AddAttribute(1, nameof(MobileAdminWorkspace.HubContent), hubContent);
        builder.AddAttribute(2, nameof(MobileAdminWorkspace.RequestNavDrawer), EventCallback.Factory.Create(this, () => _shell?.OpenNavDrawer()));
        builder.AddAttribute(3, nameof(MobileAdminWorkspace.TryCloseNavDrawer), (Func<bool>)(() => _shell?.CloseNavDrawerIfOpen() ?? false));
        builder.AddAttribute(4, nameof(MobileAdminWorkspace.IsNavDrawerOpen), (Func<bool>)(() => _shell?.IsNavDrawerOpen ?? false));
        builder.CloseComponent();
    };

    protected override void OnInitialized()
    {
        Appearance.Changed += OnAppearanceChanged;
        _mobileState.Changed += OnMobileStateChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        await Appearance.InitializeAsync();
        await SyncViewportWatcherAsync();
        StateHasChanged();
    }

    private void OnAppearanceChanged() => _ = InvokeAsync(async () =>
    {
        await SyncViewportWatcherAsync();
        StateHasChanged();
    });

    private void OnMobileStateChanged() => InvokeAsync(StateHasChanged);

    private async Task SyncViewportWatcherAsync()
    {
        if (Appearance.MobileAdminWorkspace && !_watchingViewport)
        {
            _watchingViewport = true;
            _selfRef ??= DotNetObjectReference.Create(this);
            try { _isMobileViewport = await JS.InvokeAsync<bool>("dashboardAppearance.watchMobileViewport", _selfRef); }
            catch (JSException) { _isMobileViewport = false; }
        }
        else if (!Appearance.MobileAdminWorkspace && _watchingViewport)
        {
            _watchingViewport = false;
            try { await JS.InvokeVoidAsync("dashboardAppearance.unwatchMobileViewport"); }
            catch (JSException) { }
            await _mobileState.FlushAllDirtyGradesAsync();
            _isMobileViewport = false;
        }
    }

    [JSInvokable]
    public async Task OnMobileViewportChanged(bool isMobile)
    {
        if (_isMobileViewport == isMobile) return;
        if (!isMobile) await _mobileState.FlushAllDirtyGradesAsync();
        _isMobileViewport = isMobile;
        await InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        Appearance.Changed -= OnAppearanceChanged;
        _mobileState.Changed -= OnMobileStateChanged;
        if (_watchingViewport)
        {
            try { await JS.InvokeVoidAsync("dashboardAppearance.unwatchMobileViewport"); }
            catch (JSException) { }
        }
        _selfRef?.Dispose();
        _mobileState.Dispose();
    }
}
