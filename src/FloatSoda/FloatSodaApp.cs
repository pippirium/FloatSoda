using System.Collections.Concurrent;
using FloatSoda.Core;
using FloatSoda.Engine;
using FloatSoda.Engine.Abstractions.Scheduling;
using FloatSoda.OVR;
using FloatSoda.OVR.Exceptions;
using FloatSoda.OVR.Input;
using FloatSoda.Widgets;
using Microsoft.Extensions.Logging;
using DesktopWindow = FloatSoda.Widgets.DesktopWindow;
using EngineDesktopWindow = FloatSoda.Engine.Desktop.DesktopWindow;
using EngineOverlayWindow = FloatSoda.Engine.OVR.OverlayWindow;
using OverlayWindow = FloatSoda.Widgets.OverlayWindow;

namespace FloatSoda;

/// <summary>OpenVRのイベント処理と各ウィンドウのフレーム処理を実行するFloatSodaアプリケーションです。</summary>
/// <remarks>作成したウィンドウはメインループで初期化され、描画処理は専用のレンダースレッドへ送られます。</remarks>
/// <seealso cref="WidgetBinding"/>
public class FloatSodaApp : IDisposable
{
    private readonly IOTaskRunner _ioTaskRunner;
    private readonly RenderPostTaskRunner _renderPostTaskRunner;

    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, WidgetBinding> _bindings = [];

    private OVRApplication? _openVR;
    private VRSystemEventDispatcher? _dispatcher;
    private VRInputUpdater? _inputUpdater;
    private readonly IReadOnlyList<InputActionMap> _inputActionMaps;

    private readonly CancellationTokenSource _cts = new();
    private readonly IFramePacer _mainFramePacer;

    private readonly OVRAppInfo _appInfo;

    /// <summary>フレームタイムスタンプの供給元。テストではFakeTimeProvider等に差し替え可能。</summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>経過時間のゼロ点(アプリ生成時)。壁時計ではなく単調タイムスタンプを使う。</summary>
    private readonly long _startTimestamp;

    private bool _disposed;
    private readonly ConcurrentQueue<Action> _pendingTasks = new();
    private readonly ConcurrentQueue<Action> _renderShutdownCallbacks = new();

    private static readonly ConcurrentDictionary<FloatSodaApp, byte> ActiveApps = new();

    internal FloatSodaApp(
        IFramePacer mainFramePacer,
        IFramePacer renderFramePacer,
        OVRAppInfo appInfo,
        IOTaskRunner ioTaskRunner,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null,
        IReadOnlyList<InputActionMap>? inputActionMaps = null
    )
    {
        _mainFramePacer = mainFramePacer;
        _ioTaskRunner = ioTaskRunner;
        _appInfo = appInfo;
        _inputActionMaps = inputActionMaps ?? [];
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startTimestamp = _timeProvider.GetTimestamp();
        _renderPostTaskRunner = new RenderPostTaskRunner(
            "RenderThread",
            renderFramePacer,
            loggerFactory?.CreateLogger<RenderPostTaskRunner>()
        );
        _renderPostTaskRunner.BeforeGLFWTerminate = ReleaseBindingsOnRenderThread;
        _logger = loggerFactory?.CreateLogger<FloatSodaApp>();
        ActiveApps.TryAdd(this, 0);
    }

    /// <summary>
    /// ホットリロード（MetadataUpdateHandler）から任意スレッドで呼ばれる。
    /// 各アプリのメインループにReassembleを積み、次フレームで全Widgetツリーを再ビルドさせる。
    /// </summary>
    internal static void ScheduleReassembleAll()
    {
        foreach (var app in ActiveApps.Keys)
        {
            app._pendingTasks.Enqueue(app.Reassemble);
        }
    }

    /// <summary>任意スレッドからメインスレッドの次フレーム処理へアクションを投入します。</summary>
    /// <remarks>
    /// HTTP サーバーや音声認識など外部由来のイベントからウィジェットツリーを更新する際の投入口として使用します。
    /// 投入されたアクションは次フレームの先頭（<see cref="MainLoop"/> のキュー消化）で実行されます。
    /// </remarks>
    public void Post(Action action) => _pendingTasks.Enqueue(action);

    /// <summary>
    /// OpenVRテクスチャの提出など、レンダースレッドに所属する処理を投入します。
    /// このAPIはウィジェットの描画先を変更せず、既存のGL/Skia描画と同一スレッドで
    /// OpenVR APIへ提出する追加処理を直列化するために利用できます。
    /// </summary>
    /// <remarks>
    /// 処理はレンダースレッドの次の更新時に実行されます。実行時間の長い処理を
    /// 渡さず、停止時に実行されない可能性があることを考慮してください。
    /// </remarks>

    /// <summary>
    /// OpenVRが終了する前に、レンダースレッドで実行する解放処理を登録します。
    /// 他の外部GPU資源もGLFW終了前に安全に解放できます。
    /// </summary>
    public void RegisterRenderShutdown(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _renderShutdownCallbacks.Enqueue(action);
    }

    public void PostRender(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _renderPostTaskRunner.PostTask(() =>
        {
            if (!_disposed && _renderPostTaskRunner.IsRunning)
                action();
        });
    }

    private void Reassemble()
    {
        foreach (var (_, binding) in _bindings)
        {
            binding.Reassemble();
        }

        _logger?.LogInformation("ホットリロード: 全Widgetツリーを再ビルドします");
    }

    /// <summary>
    /// ウィンドウ定義 <see cref="WindowWidget"/> からウィンドウを作成します。
    /// <see cref="OverlayWindow"/> 系はOpenVRオーバーレイとして、<see cref="DesktopWindow"/> は
    /// デスクトップ上の可視ウィンドウとして表示されます。<see cref="WindowWidget"/> はウィジェットツリーの
    /// ルートとしてマウントされ、<see cref="WindowWidget.Size"/> が null の場合、ウィンドウのサイズは
    /// <see cref="InheritedWidget.Child"/> のレイアウト結果に追従します。
    /// </summary>
    public void CreateWindow(WindowWidget window)
    {
        Action<WidgetBinding> initialize = window switch
        {
            OverlayWindow overlayWindow => binding =>
            {
                // OpenVR作成時のエラーをメインループへ戻し、レンダースレッドで握りつぶさない。
                var overlay = overlayWindow.CreateOverlay();
                binding.SetPendingOverlay(overlay);
                binding.EnsureInitialized(
                    window.Title,
                    _renderPostTaskRunner,
                    renderer => new EngineOverlayWindow(overlay, renderer, overlayWindow.Dpm)
                );
            },
            DesktopWindow => binding =>
                binding.EnsureInitialized(
                    window.Title,
                    _renderPostTaskRunner,
                    renderer => new EngineDesktopWindow(renderer),
                    visible: true
                ),
            _ => throw new NotSupportedException(
                $"{window.GetType().Name} は未対応のウィンドウ種別です。"
            ),
        };

        _pendingTasks.Enqueue(() =>
        {
            var title = window.Title;
            var widgetBinding = new WidgetBinding();
            _bindings.TryAdd(title, widgetBinding);
            initialize(widgetBinding);
            widgetBinding.AttachRootWidget(window);
            _logger?.LogInformation("{Title}を作成しました", title);
        });
    }

    /// <summary>アプリケーションを初期化し、停止要求を受けるまでメインループを実行します。</summary>
    /// <remarks>メインループ終了時には、このインスタンスが保持するOpenVRおよびレンダースレッドのリソースを解放します。</remarks>
    [STAThread]
    public void Run() => Run(CancellationToken.None, static () => { }, static () => { });

    internal void Run(CancellationToken cancellationToken, Action started, Action stopping)
    {
        using var cancellationRegistration = cancellationToken.Register(RequestStop);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Initialize();
            started();

            MainLoop();
        }
        finally
        {
            try
            {
                stopping();
            }
            finally
            {
                Dispose();
            }
        }
    }

    internal void RequestStop()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // すでに終了処理が完了している場合、追加の停止要求は何もしない。
        }
    }

    private void MainLoop()
    {
        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                while (_pendingTasks.TryDequeue(out var task))
                {
                    task();
                }
            }
            catch (Exception e)
            {
                _logger?.LogError("タスクエラー: {Exception}", e);
                break;
            }

            try
            {
                PollEvents();
                _inputUpdater?.Update();
            }
            catch (Exception e)
            {
                _logger?.LogError("イベント処理エラー: {Exception}", e);
                break;
            }

            try
            {
                DrawFrame();
            }
            catch (Exception e)
            {
                _logger?.LogError("描画エラー: {Exception}", e);
                break;
            }

            _mainFramePacer.WaitForNextFrame(_cts.Token);
        }
    }

    private void Initialize()
    {
        try
        {
            _openVR = new OVRApplication(_appInfo);

            try
            {
                _openVR.Identify();
            }
            catch (VRApplicationException e)
            {
                // マニフェスト未登録のAppKeyでも起動できるように、識別失敗は致命的エラーにしない
                // (AutoLaunch/シーン遷移などマニフェスト連携機能のみが動作しなくなる)。
                _logger?.LogWarning(
                    "SteamVRへのアプリケーション識別に失敗しました: {Message}",
                    e.Message
                );
            }

            _dispatcher = new VRSystemEventDispatcher();

            _dispatcher.Register(
                EVREventType.VREvent_Quit,
                (in _) =>
                {
                    _openVR?.OVRSystem.AcknowledgeQuit_Exiting();
                    _cts.Cancel();
                }
            );

            _dispatcher.Register(
                EVREventType.VREvent_ProcessQuit,
                (in VREvent_t vrEvent) =>
                {
                    if (vrEvent.data.process.pid == (uint)Environment.ProcessId)
                        _cts.Cancel();
                }
            );

            // 起動時にコントローラーが未接続だったDeviceTrackedWindowへ、接続/ロール確定を機に再適用する。
            _dispatcher.Register(
                EVREventType.VREvent_TrackedDeviceActivated,
                (in _) => ReapplyPendingDeviceTrackedTransforms()
            );

            _dispatcher.Register(
                EVREventType.VREvent_TrackedDeviceRoleChanged,
                (in _) => ReapplyPendingDeviceTrackedTransforms()
            );

            if (_inputActionMaps.Count > 0)
            {
                try
                {
                    var manifestPath = ActionManifestWriter.Write(_appInfo.Key, _inputActionMaps);
                    _inputUpdater = new VRInputUpdater(manifestPath, _inputActionMaps);
                }
                catch (VRInputException e)
                {
                    // 入力が使えなくてもオーバーレイの表示は継続できるため、致命的エラーにしない。
                    _logger?.LogWarning(
                        "アクション入力の初期化に失敗しました: {Message}",
                        e.Message
                    );
                }
            }

            _ioTaskRunner.Start(_cts.Token);
            _renderPostTaskRunner.Start(_cts.Token);
        }
        catch (OpenVRSystemException<EVRInitError> e)
        {
            _logger?.LogError("OpenVRの初期化に失敗しました: {Message}", e.Message);
            throw;
        }
        catch (Exception e)
        {
            _logger?.LogError("致命的な起動エラー: {Message}", e.Message);
            throw;
        }
    }

    private void PollEvents() => _dispatcher?.PollEvents();

    private void ReapplyPendingDeviceTrackedTransforms()
    {
        foreach (var (_, binding) in _bindings)
        {
            binding.ReapplyDeviceTrackedTransform();
        }
    }

    private void DrawFrame()
    {
        // 1フレーム1回だけサンプリングし、全ウィンドウに同一のタイムスタンプを配る
        var elapsed = _timeProvider.GetElapsedTime(_startTimestamp);

        foreach (var (_, binding) in _bindings)
        {
            binding.BeginFrame(elapsed);
        }
    }

    /// <summary>
    /// 全ウィンドウの描画リソースをレンダースレッド上で解放します。
    /// </summary>
    /// <remarks>
    /// オーバーレイを破棄せず残すかはウィンドウごとに <see cref="ShouldKeepOverlay"/> で決めます。
    /// GLFWの終了前（<see cref="RenderPostTaskRunner.BeforeGLFWTerminate"/>）と、
    /// アプリ破棄時にレンダースレッドが既に止まっている場合の両方から呼ばれます。
    /// </remarks>
    private void ReleaseBindingsOnRenderThread()
    {
        while (_renderShutdownCallbacks.TryDequeue(out var cleanup))
        {
            try
            {
                cleanup();
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "外部GPUリソースの解放に失敗しました");
            }
        }

        foreach (var (title, binding) in _bindings)
        {
            try
            {
                binding.ReleaseResources(destroy: !ShouldKeepOverlay(title));
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "{Title}の描画リソース解放に失敗しました", title);
            }
        }

        _bindings.Clear();
    }

    /// <summary>
    /// アプリ終了時にオーバーレイを破棄せず残すべきかを判定します。
    /// </summary>
    /// <param name="title">判定するウィンドウのタイトル。</param>
    /// <returns>ルートが <see cref="OverlayWindow"/> かつ <see cref="OverlayWindow.KeepOverlayAfterExit"/> が
    /// <see langword="true"/> の場合は<see langword="true"/>。それ以外と、まだルートが接続されていない場合は<see langword="false"/>。</returns>
    /// <remarks>解放を予約したウィンドウを二重解放しないよう、判定後はそのウィンドウを管理対象から外します。</remarks>
    private bool ShouldKeepOverlay(string title)
    {
        if (!_bindings.TryGetValue(title, out var binding))
            return false;

        var keep = binding.RootWidget is OverlayWindow { KeepOverlayAfterExit: true };
        if (keep)
        {
            _bindings.TryRemove(title, out _);
        }

        return keep;
    }

    /// <summary>メインループへ停止を要求し、レンダースレッドとOpenVRリソースを解放します。</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        ActiveApps.TryRemove(this, out _);

        // レンダースレッドを GLFW.Terminate() より先に停止し、解放を完了させる。
        if (disposing)
        {
            _cts.Cancel();

            _renderPostTaskRunner.StopAndWaitForShutdown();
            _ioTaskRunner.Stop();

            _cts.Dispose();
        }

        _openVR?.Dispose();
        _openVR = null;

        _disposed = true;
    }
}
