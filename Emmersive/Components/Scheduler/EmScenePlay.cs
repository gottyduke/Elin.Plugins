using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using Emmersive.API;
using Emmersive.API.Plugins;
using Emmersive.API.Services;
using Emmersive.API.ThirdParty;
using Emmersive.Contexts;
using Emmersive.Contexts.Memory;
using Emmersive.Helper;
using Emmersive.LangMod;
using EModding.Helper.Runtime.Exceptions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using ReflexCLI.Attributes;
using UniTasklet = Emmersive.Helper.UniTasklet;

namespace Emmersive.Components;

public partial class EmScheduler
{
    private static DateTime _lastParsePopup = DateTime.MinValue;

    [ConsoleCommand("test_current")]
    public static void RequestScenePlayImmediate(Chara? focus = null)
    {
        var dryRun = Mode == SchedulerMode.DryRun;
        if (!CheckSceneRequest(dryRun)) {
            RestoreFromDryRun();
            return;
        }

        focus ??= pc;
        var nearby = NearbyCharaContext.GetNearbyChara(focus);
        if (nearby.Count == 0 && !dryRun) {
            EmMod.Popup<EmScheduler>("em_ui_no_nearby".Loc(EmConfig.Context.NearbyRadius.Value));
            return;
        }

        var builder = BuildSceneContext(focus, nearby, null);

        builder.IsManual = true;
        RequestScenePlayWithContext(builder);
    }

    internal static bool CheckSceneRequest(bool dryRun)
    {
        string? error = null;
        if (!core.IsGameStarted) {
            error = "em_ui_need_game";
        } else if (!dryRun && Mode == SchedulerMode.Stop) {
            error = "em_ui_scheduler_off";
        } else if (ApiPoolSelector.Instance.Providers.Count == 0) {
            error = "em_ui_no_service";
        } else if (!EmAi.IsAvailable) {
            error = "em_ui_all_cooling";
        } else if (IsBusy) {
            error = "em_ui_scene_requesting";
        }

        if (error is not null) {
            EmMod.Popup<EmScheduler>(error.lang());
        }

        return error is null;
    }

    internal static void RequestScenePlayWithTrigger(SceneTriggerEvent[] triggers, Chara? focus = null)
    {
        focus ??= pc;
        var nearby = NearbyCharaContext.GetNearbyChara(focus);
        var builder = BuildSceneContext(focus, nearby, triggers);
        builder.TriggerCharas = [..triggers.Select(t => t.Chara)];
        builder.ShownLines = [..triggers.Where(t => t.AlreadyShown && !t.IsPlayer).Select(t => t.Trigger)];

        RequestScenePlayWithContext(builder);
    }

    public static void RequestScenePlayWithContext(ContextBuilder contextBuilder)
    {
        ScenePlayAsync(contextBuilder).ForgetEx();
    }

    private static ContextBuilder BuildSceneContext(Chara focus, IReadOnlyList<Chara> nearby, SceneTriggerEvent[]? triggers)
    {
        var builder = ContextBuilder
            .CreateStandardPrefix()
            .Add(new NearbyCharaContext(focus))
            .Add(new NearbyThingContext(focus));

        if (EmConfig.Memory.Enabled.Value) {
            builder.Add(new MemoryContext([..nearby, pc], triggers ?? []));
        }

        builder.AddExternalProviders();

        builder.Add(ContextBuilder.RecentActionContext);

        if (triggers is { Length: > 0 }) {
            builder.Add(new SceneTriggerContext(triggers));
        }

        builder.NearbyCharas = nearby;
        return builder;
    }

    internal static async UniTask ScenePlayAsync(ContextBuilder contextBuilder, int retries = -1)
    {
        var dryRun = Mode == SchedulerMode.DryRun;
        var triggerCharas = contextBuilder.TriggerCharas;
        var nearbyCharas = contextBuilder.NearbyCharas;

        Chara[] locked = [];

        var semaphore = Semaphore;
        var acquired = false;

        try {
            await semaphore.WaitAsync(UniTasklet.SceneCts.Token);
            acquired = true;
            await UniTask.SwitchToMainThread();

            if (contextBuilder.IsManual && !dryRun) {
                EmMod.Popup<EmScheduler>("em_ui_scene_sent".lang());
            }

            locked = [
                ..nearbyCharas
                    .Append(pc)
                    .Except(triggerCharas)
                    .Distinct(),
            ];

            foreach (var chara in locked) {
                chara.Profile.LockedInRequest = true;
            }

            await ScenePlayAsyncInternal(contextBuilder, retries);
        } finally {
            foreach (var chara in triggerCharas.Concat(locked)) {
                chara.Profile.LockedInRequest = false;
            }

            if (acquired) {
                semaphore.Release();
            }

            if (dryRun) {
                RestoreFromDryRun();
            }
        }
    }

    private static async UniTask ScenePlayAsyncInternal(ContextBuilder contextBuilder, int retries)
    {
        var kernel = EmKernel.Kernel ?? EmKernel.RebuildKernel();
        var apiPool = ApiPoolSelector.Instance;

        if (!apiPool.HasAnyAvailableServices()) {
            EmMod.Debug<EmScheduler>("no service available, scene request dropped");
            return;
        }

        if (contextBuilder.Build() is not { } args) {
            EmMod.Debug<EmScheduler>("game not started, scene request dropped");
            return;
        }

        var context = args.ToHistory();

        if (retries < 0) {
            retries = Math.Max(0, Math.Min(EmConfig.Policy.Retries.Value, apiPool.Providers.Count - 1));
        }

        EmMod.Log<EmScheduler>($"scene play scheduled, retries={retries}");

        for (var attempt = 0; attempt <= retries; attempt++) {
            if (!apiPool.TryGetNextAvailable(out var provider)) {
                return;
            }

            if (await PlayOnceAsync(kernel, context, provider, contextBuilder) == PlayResult.Done) {
                return;
            }

            EmMod.Debug<EmScheduler>(attempt < retries
                ? "scene request retry"
                : "scene request has no more retries");
        }
    }

    private static async UniTask<PlayResult> PlayOnceAsync(Kernel kernel,
                                                           ChatHistory context,
                                                           IChatProvider provider,
                                                           ContextBuilder scene)
    {
        using var activity = EmActivity.StartNew(provider.Id);

        var timeout = RequestFailure.TimeoutOf(provider);
        var token = UniTasklet.SceneCts.Token;
        var zone = _zone;

        SetScenePlayDelay(timeout);
        var played = false;
        var dryRun = false;

        string? raw = null;
        string? error = null;

        try {
            var response = await provider.HandleRequest(kernel, context, activity, false, token);
            await UniTask.SwitchToMainThread();
            raw = response.Content;

            if (!core.IsGameStarted || !ReferenceEquals(_zone, zone)) {
                error = "zone changed during request, scene dropped";
                EmMod.Debug<EmScheduler>(error);
                activity.SetStatus(EmActivity.StatusType.Completed);
                return PlayResult.Done;
            }

            if (response.Content.IsEmptyOrNull) {
                error = "empty response";
                activity.SetStatus(EmActivity.StatusType.Failed);
                EmMod.Warn<EmScheduler>($"[{provider.Id}] {error}");
                return PlayResult.Done;
            }

            activity.SetStatus(EmActivity.StatusType.Completed);

            var sceneEnd = SceneDirector.Instance.Execute(response.Content!, scene.ShownLines);
            played = true;

            if (sceneEnd <= 0f && scene.IsManual) {
                EmMod.Popup<EmScheduler>("em_ui_scene_empty".lang());
            }

            pc.Profile.ResetTalkCooldown();
            GlobalCooldown = sceneEnd + EmConfig.Policy.GlobalRequestCooldown.Value;

            EmMod.Log($"scene received\n{response}");
            return PlayResult.Done;
        } catch (Exception ex) {
            await UniTask.SwitchToMainThread();

            var cause = RequestFailure.Unwrap(ex);
            error = cause.Message;
            return OnFailure(cause);
        } finally {
            if (!played) {
                SetScenePlayDelay(0f);
            }

            if (!dryRun) {
                EmEvent.RaiseSceneRequestEnd(new() {
                    Success = played,
                    ProviderId = provider.Id,
                    Error = error,
                    RawContent = raw,
                });
            }
        }

        PlayResult OnFailure(Exception ex)
        {
            switch (RequestFailure.Classify(ex, token, activity)) {
                case RequestFailure.Kind.DryRun:
                    dryRun = true;
                    break;
                case RequestFailure.Kind.Format:
                    EmMod.Warn<EmScheduler>(ex.Message);

                    if (DateTime.UtcNow - _lastParsePopup > TimeSpan.FromSeconds(60)) {
                        _lastParsePopup = DateTime.UtcNow;
                        EmMod.WarnWithPopup<EmScheduler>("em_ui_scene_parse_failed".lang());
                    }

                    break;
                case RequestFailure.Kind.Cancelled:
                    break;
                case RequestFailure.Kind.Timeout:
                    MarkUnavailable("em_ui_scene_timeout".Loc(timeout));
                    break;
                case RequestFailure.Kind.Http:
                    MarkUnavailable(RequestFailure.Describe(ex, provider));
                    return RequestFailure.IsRetryable((HttpOperationException)ex) ? PlayResult.Retry : PlayResult.Done;
                default:
                    MarkUnavailable(RequestFailure.Describe(ex, provider));
                    DebugThrow.Void(ex);
                    break;
            }

            return PlayResult.Done;
        }

        void MarkUnavailable(string reason)
        {
            error = reason;
            EmMod.Warn<EmScheduler>($"scene request failed: {provider.Id}\n{reason}");
            provider.MarkUnavailable(reason);
        }
    }

    private enum PlayResult
    {
        Done,
        Retry,
    }
}