using System.Reflection;
using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Frontend.Shared.Profiles;
using Frontend.Shared.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;
using Xunit;
using ProfileMediaComponent = Frontend.Shared.Profiles.ProfileMedia;

namespace FunAndChecks.Tests;

public class FrontendMediaLifecycleTests
{
    [Fact]
    public async Task Editor_WhenSessionClearsDuringCropConfiguration_DoesNotConfigureRemovedMedia()
    {
        var module = new RecordingModule("configureCrop");
        var editor = CreateEditor(module);
        var rendering = editor.AfterRenderAsync();
        await module.PendingCall.WaitAsync(TimeSpan.FromSeconds(5));

        await InvokePrivateAsync(editor, "ClearSessionAsync");
        module.Resume();
        var exception = await Record.ExceptionAsync(() => rendering.WaitAsync(TimeSpan.FromSeconds(5)));

        try
        {
            exception.Should().BeNull();
            module.Calls.Should().Contain("configureCrop");
            module.Calls.Should().NotContain(["attachTimeline", "configureTimeline", "loopSegment"]);
        }
        finally { await editor.DisposeAsync(); }
    }

    [Fact]
    public async Task Editor_WhenDisposedDuringCropConfiguration_DoesNotContinueInterop()
    {
        var module = new RecordingModule("configureCrop");
        var editor = CreateEditor(module);
        var rendering = editor.AfterRenderAsync();
        await module.PendingCall.WaitAsync(TimeSpan.FromSeconds(5));

        await editor.DisposeAsync();
        module.Resume();
        var exception = await Record.ExceptionAsync(() => rendering.WaitAsync(TimeSpan.FromSeconds(5)));

        exception.Should().BeNull();
        module.Disposals.Should().Be(1);
        module.Calls.Should().NotContain(["attachTimeline", "configureTimeline", "loopSegment"]);
    }

    [Fact]
    public async Task Editor_WhenImportCompletesAfterDisposal_DisposesModuleWithoutAttaching()
    {
        var runtime = new PendingImportRuntime();
        var module = new RecordingModule();
        var editor = new TestMediaEditor();
        SetProperty(editor, "JS", runtime);
        var rendering = editor.AfterRenderAsync();
        await runtime.ImportStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var disposing = editor.DisposeAsync().AsTask();
        runtime.Complete(module);
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        var exception = await Record.ExceptionAsync(() => rendering.WaitAsync(TimeSpan.FromSeconds(5)));

        exception.Should().BeNull();
        module.Calls.Should().BeEmpty();
        module.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task Editor_LocalStillFlow_MakesZeroPreviewOrFrameRequests_AndUploadsPreRenderedCrop()
    {
        var serverSessionId = Guid.NewGuid();
        var sessionJson = $$"""{"id":"{{serverSessionId}}","width":512,"height":512,"durationSeconds":0,"kind":"Image","canAnimate":false,"expiresAtUtc":"2030-01-01T00:00:00Z"}""";
        var module = new LocalEditorModule(
            openResult: new { localId = 7, width = 800, height = 600, durationSeconds = 4.0, kind = "Gif", canAnimate = true, previewUrl = "blob:local-gif", useCanvas = true, error = (string?)null },
            uploadBody: sessionJson,
            preRendered: true);
        var handler = new MediaResponseHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        MediaSelection? savedSelection = null;

        var editor = new TestMediaEditor();
        SetField(editor, "_module", module);
        SetProperty(editor, "Api", new ProfileApi(http, Substitute.For<IStringLocalizer<AppStrings>>()));
        SetProperty(editor, "OutputWidth", 512);
        SetProperty(editor, "OutputHeight", 512);
        SetProperty(editor, "Save", (Func<MediaSelection, Task<bool>>)(selection =>
        {
            savedSelection = selection;
            return Task.FromResult(true);
        }));

        await InvokePrivateAsync(editor, "UploadCoreAsync");
        await editor.SetStillModeAsync(true);
        await editor.TimelineChangedAsync(0, 4, 1.8);
        handler.Requests.Should().BeEmpty("opening and scrubbing frames must stay completely on the client");

        await InvokePrivateAsync(editor, "SaveAsync");
        await editor.DisposeAsync();

        handler.Requests.Should().BeEmpty("upload happened in JS and consumed session does not call DELETE");
        savedSelection.Should().NotBeNull();
        savedSelection!.SessionId.Should().Be(serverSessionId);
        savedSelection.Media.Should().Be(new MediaRenderRequest(0, 0, 1, 1, 0, 0, 0, "Still"));
        module.Calls.Should().Contain("renderStillAndUpload");
        module.ReleasedLocalIds.Should().Contain(7);
    }

    [Fact]
    public async Task Editor_WhenSaveCallbackFails_CancelsTemporaryServerSessionImmediately()
    {
        var serverSessionId = Guid.NewGuid();
        var sessionJson = $$"""{"id":"{{serverSessionId}}","width":320,"height":320,"durationSeconds":3.5,"kind":"Gif","canAnimate":true,"expiresAtUtc":"2030-01-01T00:00:00Z"}""";
        var module = new LocalEditorModule(
            openResult: new { localId = 11, width = 320, height = 320, durationSeconds = 3.5, kind = "Gif", canAnimate = true, previewUrl = "blob:local-gif", useCanvas = true, error = (string?)null },
            uploadBody: sessionJson,
            preRendered: false);
        var handler = new MediaResponseHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };

        var editor = new TestMediaEditor();
        SetField(editor, "_module", module);
        SetProperty(editor, "Api", new ProfileApi(http, Substitute.For<IStringLocalizer<AppStrings>>()));
        SetProperty(editor, "Save", (Func<MediaSelection, Task<bool>>)(_ => Task.FromResult(false)));

        await InvokePrivateAsync(editor, "UploadCoreAsync");
        await InvokePrivateAsync(editor, "SaveAsync");

        try
        {
            module.Calls.Should().Contain("uploadLocalSource");
            handler.MethodRequests.Should().Equal($"DELETE /api/media/editor-sessions/{serverSessionId}");
        }
        finally { await editor.DisposeAsync(); }
    }

    [Fact]
    public async Task SelectionPreview_Animated_LoadsSessionPreviewAndPreservesCropAndClip()
    {
        var module = new PreviewModule();
        var handler = new MediaResponseHandler();
        var selection = new MediaSelection(Guid.NewGuid(), new(.25, .125, .5, .25, 1, 4, 2, "Animated"));
        var preview = CreateSelectionPreview(selection, module, handler);

        await preview.ParametersSetAsync();
        await preview.AfterRenderAsync();

        try
        {
            handler.Requests.Should().Equal($"/api/media/editor-sessions/{selection.SessionId}/preview?poster=false");
            GetField(preview, "_url").Should().Be("blob:preview-1");
            GetProperty(preview, "CropStyle").Should().Be("width:200%;height:400%;left:-50%;top:-50%;right:auto;bottom:auto;object-fit:fill;max-width:none");
            module.Calls.Single(c => c.Identifier == "objectUrl").Args[1].Should().Be("video/mp4");
            module.Calls.Single(c => c.Identifier == "loopSegment").Args.Skip(1).Should().Equal(1d, 4d, false);
        }
        finally { await preview.DisposeAsync(); }

        module.ReleasedUrls.Should().Equal("blob:preview-1");
        module.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task SelectionPreview_Still_LoadsSelectedFrameAsImage()
    {
        var module = new PreviewModule();
        var handler = new MediaResponseHandler();
        var selection = new MediaSelection(Guid.NewGuid(), new(0, 0, 1, 1, 0, 5, 2.75, "Still"));
        var preview = CreateSelectionPreview(selection, module, handler);

        await preview.ParametersSetAsync();
        await preview.AfterRenderAsync();

        try
        {
            handler.Requests.Should().Equal($"/api/media/editor-sessions/{selection.SessionId}/frame?timeSeconds=2.75");
            GetField(preview, "_url").Should().Be("blob:preview-1");
            module.Calls.Single(c => c.Identifier == "objectUrl").Args[1].Should().Be("image/webp");
            module.Calls.Should().NotContain(c => c.Identifier == "loopSegment");
        }
        finally { await preview.DisposeAsync(); }

        module.ReleasedUrls.Should().Equal("blob:preview-1");
    }

    [Fact]
    public async Task SelectionPreview_WhenOlderUrlArrivesLate_PreservesNewPreviewAndReleasesBoth()
    {
        var module = new PreviewModule(pauseFirstUrl: true);
        var handler = new MediaResponseHandler();
        var firstSelection = new MediaSelection(Guid.NewGuid(), new(0, 0, 1, 1, 0, 5, 1, "Still"));
        var preview = CreateSelectionPreview(firstSelection, module, handler);
        var firstLoading = preview.ParametersSetAsync();
        await module.FirstUrlStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var currentSelection = firstSelection with { Media = firstSelection.Media with { FrameSeconds = 3 } };
        SetProperty(preview, "Selection", currentSelection);
        await preview.ParametersSetAsync();
        module.ResumeFirstUrl();
        await firstLoading.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            GetField(preview, "_url").Should().Be("blob:preview-2");
            GetField(preview, "_loaded").Should().Be(currentSelection);
            module.ReleasedUrls.Should().Equal("blob:preview-1");
        }
        finally { await preview.DisposeAsync(); }

        module.ReleasedUrls.Should().Equal("blob:preview-1", "blob:preview-2");
        module.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task SelectionPreview_WhenDisposedDuringObjectUrlCreation_ReleasesLateUrlBeforeModule()
    {
        var module = new PreviewModule(pauseFirstUrl: true);
        var handler = new MediaResponseHandler();
        var selection = new MediaSelection(Guid.NewGuid(), new(0, 0, 1, 1, 0, 5, 1, "Still"));
        var preview = CreateSelectionPreview(selection, module, handler);
        var loading = preview.ParametersSetAsync();
        await module.FirstUrlStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var disposing = preview.DisposeAsync().AsTask();
        var prematureDisposals = module.Disposals;
        module.ResumeFirstUrl();
        await Task.WhenAll(loading, disposing).WaitAsync(TimeSpan.FromSeconds(5));

        prematureDisposals.Should().Be(0);
        module.Calls.Select(c => c.Identifier).Should().Equal("objectUrl", "release", "dispose");
        module.ReleasedUrls.Should().Equal("blob:preview-1");
        module.Disposals.Should().Be(1);
        GetField(preview, "_url").Should().BeNull();
    }

    [Fact]
    public async Task Profile_WhenOldLeaseFinishesReleasing_DoesNotClearNewPreview()
    {
        var releaseStarted = NewCompletion();
        var releaseCompleted = NewCompletion();
        var profile = new ProfileMediaComponent();
        var oldLease = new MediaBlobLease("blob:old", async () =>
        {
            releaseStarted.TrySetResult();
            await releaseCompleted.Task;
        });
        SetField(profile, "_blob", oldLease);
        SetField(profile, "_url", oldLease.Url);
        var releasing = InvokePrivateAsync(profile, "ReleaseAsync");
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var newId = Guid.NewGuid();
        var newLease = new MediaBlobLease("blob:new", () => ValueTask.CompletedTask);
        var newPoster = new MediaBlobLease("blob:new-poster", () => ValueTask.CompletedTask);
        SetField(profile, "_blob", newLease);
        SetField(profile, "_posterBlob", newPoster);
        SetField(profile, "_url", newLease.Url);
        SetField(profile, "_poster", newPoster.Url);
        SetField(profile, "_loaded", newId);
        releaseCompleted.TrySetResult();
        await releasing.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            GetField(profile, "_blob").Should().BeSameAs(newLease);
            GetField(profile, "_posterBlob").Should().BeSameAs(newPoster);
            GetField(profile, "_url").Should().Be(newLease.Url);
            GetField(profile, "_poster").Should().Be(newPoster.Url);
            GetField(profile, "_loaded").Should().Be(newId);
        }
        finally
        {
            await InvokePrivateAsync(profile, "ReleaseAsync");
            await profile.DisposeAsync();
        }
    }

    [Fact]
    public async Task Profile_StaticMedia_FetchesOnlyMainImage_AndPublicMediaUsesAchievementEndpoint()
    {
        var module = new PreviewModule();
        var runtime = new PendingImportRuntime();
        runtime.Complete(module);
        var handler = new MediaResponseHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var api = new ProfileApi(http, Substitute.For<IStringLocalizer<AppStrings>>());
        await using var cache = new ProfileMediaCache(api, runtime, new AdjustableAuthStateProvider("user-1"));

        using var renderer = new NoOpRenderer();
        var staticId = Guid.NewGuid();
        var animatedId = Guid.NewGuid();
        var staticComponent = CreateProfileMedia(renderer, cache, runtime,
            new MediaDto(staticId, "image/webp", 512, 512, 0, IsAnimated: false, HasPoster: true), isPublic: true);
        var animatedComponent = CreateProfileMedia(renderer, cache, runtime,
            new MediaDto(animatedId, "video/mp4", 512, 512, 3, IsAnimated: true, HasPoster: true), isPublic: true);

        try
        {
            await renderer.Dispatcher.InvokeAsync(() => staticComponent.VisibilityChangedAsync(true));
            await renderer.Dispatcher.InvokeAsync(() => animatedComponent.VisibilityChangedAsync(true));

            handler.Requests.Should().Equal(
                $"/api/achievements/media/{staticId}?poster=False",
                $"/api/achievements/media/{animatedId}?poster=False",
                $"/api/achievements/media/{animatedId}?poster=True");
            GetField(staticComponent, "_poster").Should().BeNull();
            GetField(animatedComponent, "_poster").Should().NotBeNull();
        }
        finally
        {
            await staticComponent.DisposeAsync();
            await animatedComponent.DisposeAsync();
        }
    }

    [Fact]
    public async Task Cache_ReusesIdleBlobsAcrossScroll_EvictsOldestIdle_InvalidatesBroken_AndClearsOnAccountChange()
    {
        var module = new PreviewModule();
        var runtime = new PendingImportRuntime();
        runtime.Complete(module);
        var handler = new MediaResponseHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var api = new ProfileApi(http, Substitute.For<IStringLocalizer<AppStrings>>());
        var auth = new AdjustableAuthStateProvider("user-1");
        await using var cache = new ProfileMediaCache(api, runtime, auth, maxIdleEntries: 2);

        var first = new MediaDto(Guid.NewGuid(), "image/webp", 256, 256, 0, false, false);
        var second = new MediaDto(Guid.NewGuid(), "image/webp", 256, 256, 0, false, false);
        var third = new MediaDto(Guid.NewGuid(), "image/webp", 256, 256, 0, false, false);

        var lease1 = await cache.AcquireAsync(first, poster: false, publicMedia: true);
        await lease1.DisposeAsync();

        // Scrolling back into view reuses the cached blob without hitting the network again.
        var reused1 = await cache.AcquireAsync(first, poster: false, publicMedia: true);
        reused1.Url.Should().Be("blob:preview-1");
        handler.Requests.Should().ContainSingle();
        module.ReleasedUrls.Should().BeEmpty();

        var lease2 = await cache.AcquireAsync(second, poster: false, publicMedia: true);
        await lease2.DisposeAsync();
        await reused1.DisposeAsync(); // order in idle LRU: second (oldest), then first (newest)

        // Third idle entry evicts 'second' (oldest idle), keeping 'first'.
        var lease3 = await cache.AcquireAsync(third, poster: false, publicMedia: true);
        await lease3.DisposeAsync();
        module.ReleasedUrls.Should().Equal("blob:preview-2");

        var stillCachedFirst = await cache.AcquireAsync(first, poster: false, publicMedia: true);
        stillCachedFirst.Url.Should().Be("blob:preview-1");
        handler.Requests.Count.Should().Be(3);

        // Explicit invalidation (@onerror) forces eviction and re-fetch on next acquire.
        await stillCachedFirst.InvalidateAsync();
        module.ReleasedUrls.Should().Equal("blob:preview-2", "blob:preview-1");
        var reloadedFirst = await cache.AcquireAsync(first, poster: false, publicMedia: true);
        reloadedFirst.Url.Should().Be("blob:preview-4");
        await reloadedFirst.DisposeAsync();

        // Account switch revokes all remaining cached blobs.
        auth.SetUser("user-2");
        await Task.Yield();
        module.ReleasedUrls.Take(2).Should().Equal("blob:preview-2", "blob:preview-1");
        module.ReleasedUrls.Skip(2).Should().BeEquivalentTo(["blob:preview-3", "blob:preview-4"]);
    }

    private static ProfileMediaComponent CreateProfileMedia(NoOpRenderer renderer, ProfileMediaCache cache, IJSRuntime js, MediaDto media, bool isPublic)
    {
        var component = new ProfileMediaComponent();
        renderer.Attach(component);
        SetProperty(component, "Cache", cache);
        SetProperty(component, "JS", js);
        SetProperty(component, "Media", media);
        SetProperty(component, "Public", isPublic);
        return component;
    }

    private static TestMediaEditor CreateEditor(RecordingModule module)
    {
        var editor = new TestMediaEditor();
        SetField(editor, "_module", module);
        SetField(editor, "_session", new MediaSessionDto(Guid.NewGuid(), 640, 480, 5, "Video", true, DateTime.UtcNow.AddMinutes(5)));
        SetField(editor, "_configurePreview", true);
        // The session has already been consumed, so cleanup does not call the API.
        SetField(editor, "_consumed", true);
        return editor;
    }

    private static TestSelectionPreview CreateSelectionPreview(MediaSelection selection, PreviewModule module, MediaResponseHandler handler)
    {
        var runtime = new PendingImportRuntime();
        runtime.Complete(module);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var preview = new TestSelectionPreview();
        SetProperty(preview, "Selection", selection);
        SetProperty(preview, "Api", new ProfileApi(http, Substitute.For<IStringLocalizer<AppStrings>>()));
        SetProperty(preview, "JS", runtime);
        return preview;
    }

    private static Type ComponentType(object component) => component switch
    {
        MediaEditor => typeof(MediaEditor),
        MediaSelectionPreview => typeof(MediaSelectionPreview),
        _ => typeof(ProfileMediaComponent)
    };
    private static FieldInfo Field(object component, string name) => ComponentType(component).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void SetField(object component, string name, object? value) => Field(component, name).SetValue(component, value);
    private static object? GetField(object component, string name) => Field(component, name).GetValue(component);
    private static void SetProperty(object component, string name, object value) =>
        ComponentType(component).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(component, value);
    private static object? GetProperty(object component, string name) =>
        ComponentType(component).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(component);
    private static Task InvokePrivateAsync(object component, string name) =>
        (Task)ComponentType(component).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(component, null)!;
    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TestMediaEditor : MediaEditor
    {
        public Task AfterRenderAsync() => base.OnAfterRenderAsync(false);
        protected override Task NotifyChangedAsync() => Task.CompletedTask;
        public Task SetStillModeAsync(bool still) =>
            (Task)typeof(MediaEditor).GetMethod("SetStillAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, [still])!;
    }

    private sealed class TestSelectionPreview : MediaSelectionPreview
    {
        public Task ParametersSetAsync() => base.OnParametersSetAsync();
        public Task AfterRenderAsync() => base.OnAfterRenderAsync(false);
    }

    private sealed class MediaResponseHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> MethodRequests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            MethodRequests.Add($"{request.Method.Method} {request.RequestUri.PathAndQuery}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }

    private sealed class LocalEditorModule(object openResult, string uploadBody, bool preRendered) : IJSObjectReference
    {
        private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);
        public List<string> Calls { get; } = [];
        public List<int> ReleasedLocalIds { get; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier == "releaseLocalFile" && args is { Length: > 0 } && args[0] is int id)
            {
                ReleasedLocalIds.Add(id);
                return ValueTask.FromResult(default(TValue)!);
            }
            object? payload = identifier switch
            {
                "openLocalFile" => openResult,
                "readCrop" => new { x = 0.5, y = 0.5, zoom = 1.0 },
                "readTimeline" => new { start = 0.0, end = 3.5, frame = 1.8 },
                "renderStillAndUpload" or "uploadLocalSource" => new { status = 200, body = uploadBody, preRendered },
                _ => null
            };
            if (payload is null) return ValueTask.FromResult(default(TValue)!);
            var json = System.Text.Json.JsonSerializer.Serialize(payload, WebJson);
            return ValueTask.FromResult(System.Text.Json.JsonSerializer.Deserialize<TValue>(json, WebJson)!);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PreviewModule(bool pauseFirstUrl = false) : IJSObjectReference
    {
        private readonly TaskCompletionSource _firstStarted = NewCompletion();
        private readonly TaskCompletionSource _firstResumed = NewCompletion();
        private int _urlCount;
        public List<(string Identifier, object?[] Args)> Calls { get; } = [];
        public IEnumerable<string> ReleasedUrls => Calls.Where(c => c.Identifier == "release").Select(c => (string)c.Args[0]!);
        public Task FirstUrlStarted => _firstStarted.Task;
        public int Disposals { get; private set; }
        public void ResumeFirstUrl() => _firstResumed.TrySetResult();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier != "objectUrl") return default!;
            var number = ++_urlCount;
            if (pauseFirstUrl && number == 1)
            {
                _firstStarted.TrySetResult();
                await _firstResumed.Task;
            }
            return (TValue)(object)$"blob:preview-{number}";
        }
        public ValueTask DisposeAsync()
        {
            Disposals++;
            Calls.Add(("dispose", []));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingModule(string? pendingIdentifier = null) : IJSObjectReference
    {
        private readonly TaskCompletionSource _started = NewCompletion();
        private readonly TaskCompletionSource _resumed = NewCompletion();
        public List<string> Calls { get; } = [];
        public Task PendingCall => _started.Task;
        public int Disposals { get; private set; }
        public void Resume() => _resumed.TrySetResult();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier == pendingIdentifier)
            {
                _started.TrySetResult();
                await _resumed.Task;
            }
            return default!;
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private sealed class PendingImportRuntime : IJSRuntime
    {
        private readonly TaskCompletionSource _started = NewCompletion();
        private readonly TaskCompletionSource<IJSObjectReference> _module = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ImportStarted => _started.Task;
        public void Complete(IJSObjectReference module) => _module.TrySetResult(module);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            identifier.Should().Be("import");
            _started.TrySetResult();
            return (TValue)(object)await _module.Task;
        }
    }

    private sealed class AdjustableAuthStateProvider(string? userId) : AuthenticationStateProvider
    {
        private AuthenticationState _state = Build(userId);
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(_state);
        public void SetUser(string? nextUserId)
        {
            _state = Build(nextUserId);
            NotifyAuthenticationStateChanged(Task.FromResult(_state));
        }
        private static AuthenticationState Build(string? id) => new(id is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "jwt")));
    }

#pragma warning disable BL0006
    private sealed class NoOpRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public void Attach(IComponent component) => AssignRootComponentId(component);
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006
}
