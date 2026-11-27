using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using Timer = CounterStrikeSharp.API.Modules.Timers.Timer;
using Microsoft.Extensions.Logging;
using CounterStrikeSharp.API.Modules.Utils;

namespace MapChose;

public sealed class MapChosePlugin : BasePlugin
{
    public override string ModuleName => "MapChose";
    public override string ModuleVersion => "1.4.0";
    public override string ModuleAuthor => "JekProGamer";
    public override string ModuleDescription => "Cycles through configured CS2 maps using round time or a fixed map timer.";

    private string[] _maps = Array.Empty<string>();
    private string _currentMap = string.Empty;
    private bool _switching;
    private bool _useRoundTime = true;
    private int _mapTimeLimitMinutes = 30;
    private int _changeBeforeEndSeconds = 10;

    private DateTime _mapEndTimeUtc;
    private float _roundEndTime;
    private bool _roundTimerActive;

    private Timer? _mapTimer;
    private Timer? _roundStartDelayTimer;
    private readonly List<Timer> _notificationTimers = new();

    public override void Load(bool hotReload)
    {
        LoadConfig();
        LoadMapList();

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterEventHandler<EventRoundStart>(OnRoundStart);
        AddCommand("css_maptime", "Shows the time remaining until the next map change.", OnMapTimeCommand);

        Logger.LogInformation(
            "MapChose v{Version} loaded. Maps: {Count}; mode: {Mode}; fixed duration: {Minutes} minutes; change before round end: {Seconds} seconds.",
            ModuleVersion,
            _maps.Length,
            _useRoundTime ? "RoundTime" : "fixed timer",
            _mapTimeLimitMinutes,
            _changeBeforeEndSeconds);

        if (hotReload)
        {
            _currentMap = Server.MapName;
            Logger.LogInformation("MapChose: plugin hot-reloaded on map {Map}.", _currentMap);

            if (_useRoundTime)
            {
                Logger.LogInformation("MapChose: checking the current round after hot reload.");
                _roundStartDelayTimer = AddTimer(0.2f, StartRoundCountdown, TimerFlags.STOP_ON_MAPCHANGE);
            }
            else
            {
                StartFixedMapTimer();
            }
        }
    }

    private void OnMapStart(string mapName)
    {
        StopTimers();

        _currentMap = mapName;
        _switching = false;

        Logger.LogInformation("MapChose: map {Map} started.", _currentMap);

        if (_maps.Length < 2)
        {
            Logger.LogError("MapChose: maplist.txt must contain at least 2 valid, unique map names. Map timer was not started.");
            return;
        }

        if (_useRoundTime)
        {
            Logger.LogInformation("MapChose: RoundTime mode enabled. Waiting for the actual round_start event.");
            return;
        }

        StartFixedMapTimer();
    }

    private HookResult OnRoundStart(EventRoundStart gameEvent, GameEventInfo info)
    {
        if (!_useRoundTime || _maps.Length < 2)
            return HookResult.Continue;

        StopTimers();
        _switching = false;

        Logger.LogInformation("MapChose: round_start received on {Map}. Resetting the previous countdown.", _currentMap);

        // Read CCSGameRules just after the event so its round start time and duration are up to date.
        _roundStartDelayTimer = AddTimer(0.2f, StartRoundCountdown, TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    private void StartRoundCountdown()
    {
        _roundStartDelayTimer = null;

        var gameRules = Utilities.GetGameRules();
        if (gameRules == null)
        {
            Logger.LogWarning("MapChose: CCSGameRules is not available yet. Retrying round timer detection in 1 second.");
            _roundStartDelayTimer = AddTimer(1.0f, StartRoundCountdown, TimerFlags.STOP_ON_MAPCHANGE);
            return;
        }

        var roundStartTime = gameRules.RoundStartTime;
        var roundDuration = gameRules.RoundTime;
        var roundEndTime = roundStartTime + roundDuration;
        var remainingSeconds = roundEndTime - Server.CurrentTime;

        if (roundStartTime <= 0 || roundDuration <= 0 || remainingSeconds <= 0)
        {
            Logger.LogWarning(
                "MapChose: round timer data is not ready or has expired (start: {Start}; duration: {Duration}; remaining: {Remaining}). Waiting for the next round_start event.",
                roundStartTime,
                roundDuration,
                remainingSeconds);
            return;
        }

        _roundEndTime = roundEndTime;
        _roundTimerActive = true;

        Logger.LogInformation(
            "MapChose: round timer started. Round duration: {Duration}; time remaining: {Remaining}. Map change scheduled {LeadTime} before round end.",
            FormatDuration(roundDuration),
            FormatDuration(remainingSeconds),
            FormatDuration(_changeBeforeEndSeconds));

        ScheduleNotifications(remainingSeconds);

        var changeDelay = remainingSeconds - _changeBeforeEndSeconds;
        _mapTimer = AddTimer(Math.Max(0.1f, changeDelay), ChangeToNextMap, TimerFlags.STOP_ON_MAPCHANGE);

        Logger.LogInformation(
            "MapChose: next map change is scheduled in {Delay}.",
            FormatDuration(Math.Max(0, changeDelay)));
    }

    private void StartFixedMapTimer()
    {
        StopTimers();

        _mapEndTimeUtc = DateTime.UtcNow.AddMinutes(_mapTimeLimitMinutes);

        Logger.LogInformation(
            "MapChose: fixed timer started for {Minutes} minutes. Next map change will happen when the timer expires.",
            _mapTimeLimitMinutes);

        ScheduleNotifications(_mapTimeLimitMinutes * 60.0);
        _mapTimer = AddTimer(_mapTimeLimitMinutes * 60.0f, ChangeToNextMap, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ScheduleNotifications(double remainingAtStart)
    {
        var notices = new (int SecondsBeforeChange, string Text)[]
        {
            (300, "5 минут"),
            (60, "1 минуту"),
            (30, "30 секунд"),
            (10, "10 секунд")
        };

        foreach (var notice in notices)
        {
            if (remainingAtStart < notice.SecondsBeforeChange)
                continue;

            var delaySeconds = remainingAtStart - notice.SecondsBeforeChange;
            var capturedText = notice.Text;

            var timer = AddTimer((float)Math.Max(0.1, delaySeconds), () =>
            {
                if (!_switching)
                    PrintMapMessage($"До смены карты осталось {ChatColors.Green}{capturedText}{ChatColors.White}.");
            }, TimerFlags.STOP_ON_MAPCHANGE);

            _notificationTimers.Add(timer);
        }
    }

    private void OnMapTimeCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !player.IsValid)
            return;

        if (_switching)
        {
            player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Смена карты уже выполняется.");
            return;
        }

        TimeSpan remaining;

        if (_useRoundTime)
        {
            if (!_roundTimerActive)
            {
                player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Ожидается начало раунда.");
                return;
            }

            remaining = TimeSpan.FromSeconds(_roundEndTime - Server.CurrentTime - _changeBeforeEndSeconds);
        }
        else
        {
            if (_mapEndTimeUtc == default)
            {
                player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Таймер смены карты ещё не запущен.");
                return;
            }

            remaining = _mapEndTimeUtc - DateTime.UtcNow;
        }

        if (remaining <= TimeSpan.Zero)
        {
            player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Смена карты уже выполняется.");
            return;
        }

        player.PrintToChat(
            $"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] До смены карты осталось {ChatColors.Green}{FormatDuration(remaining.TotalSeconds)}{ChatColors.White}.");
    }

    private static string FormatDuration(double totalSeconds)
    {
        var seconds = Math.Max(0, (int)Math.Ceiling(totalSeconds));
        var time = TimeSpan.FromSeconds(seconds);

        if (time.TotalHours >= 1)
            return $"{(int)time.TotalHours} ч. {time.Minutes} мин. {time.Seconds} сек.";

        if (time.TotalMinutes >= 1)
            return $"{(int)time.TotalMinutes} мин. {time.Seconds} сек.";

        return $"{time.Seconds} сек.";
    }

    private void PrintMapMessage(string message)
    {
        Server.PrintToChatAll(
            $"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] {message}");
    }

    private void StopTimers()
    {
        _mapTimer?.Kill();
        _mapTimer = null;

        _roundStartDelayTimer?.Kill();
        _roundStartDelayTimer = null;

        foreach (var timer in _notificationTimers)
            timer.Kill();

        _notificationTimers.Clear();

        _mapEndTimeUtc = default;
        _roundEndTime = 0;
        _roundTimerActive = false;
    }

    private void ChangeToNextMap()
    {
        if (_switching || _maps.Length < 2)
            return;

        var currentIndex = Array.FindIndex(
            _maps,
            map => string.Equals(map, _currentMap, StringComparison.OrdinalIgnoreCase));

        var nextIndex = currentIndex < 0 ? 0 : (currentIndex + 1) % _maps.Length;
        var nextMap = _maps[nextIndex];

        if (string.Equals(nextMap, _currentMap, StringComparison.OrdinalIgnoreCase))
            nextMap = _maps[(nextIndex + 1) % _maps.Length];

        _switching = true;
        _roundTimerActive = false;

        Logger.LogInformation("MapChose: map timer reached its target. Changing map from {Current} to {Next}.",
            _currentMap, nextMap);

        Server.ExecuteCommand($"ds_workshop_changelevel {nextMap}");
    }

    private void LoadConfig()
    {
        var path = Path.Combine(ModuleDirectory, "mapchose.json");

        if (!File.Exists(path))
        {
            var defaultConfig = new MapChoseConfig();
            File.WriteAllText(path, JsonSerializer.Serialize(defaultConfig,
                new JsonSerializerOptions { WriteIndented = true }));
        }

        try
        {
            var json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<MapChoseConfig>(json) ?? new MapChoseConfig();

            if (config.MapTimeLimit < 1 || config.MapTimeLimit > 1440)
            {
                Logger.LogError("MapChose: map_timelimit must be between 1 and 1440 minutes. Using default 30.");
                _mapTimeLimitMinutes = 30;
            }
            else
            {
                _mapTimeLimitMinutes = config.MapTimeLimit;
            }

            _useRoundTime = config.UseRoundTime;

            if (config.ChangeBeforeEndSeconds < 0 || config.ChangeBeforeEndSeconds > 600)
            {
                Logger.LogError("MapChose: change_before_end_seconds must be between 0 and 600. Using default 10.");
                _changeBeforeEndSeconds = 10;
            }
            else
            {
                _changeBeforeEndSeconds = config.ChangeBeforeEndSeconds;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError("MapChose: failed to read mapchose.json: {Error}. Using default settings.", ex.Message);
            _mapTimeLimitMinutes = 30;
            _useRoundTime = true;
            _changeBeforeEndSeconds = 10;
        }
    }

    private void LoadMapList()
    {
        var path = Path.Combine(ModuleDirectory, "maplist.txt");

        if (!File.Exists(path))
        {
            File.WriteAllLines(path, new[]
            {
                "dm_nixware_mirage_d",
                "dm_nixware_fysnow_d"
            });
        }

        _maps = File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("#"))
            .Where(line => Regex.IsMatch(line, @"^[a-zA-Z0-9_]+$"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (_maps.Length < 2)
            Logger.LogError("MapChose: maplist.txt must contain at least 2 valid, unique map names; found {Count}.", _maps.Length);
        else
            Logger.LogInformation("MapChose: loaded map rotation: {Maps}", string.Join(", ", _maps));
    }

    private sealed class MapChoseConfig
    {
        [JsonPropertyName("use_round_time")]
        public bool UseRoundTime { get; set; } = true;

        [JsonPropertyName("map_timelimit")]
        public int MapTimeLimit { get; set; } = 30;

        [JsonPropertyName("change_before_end_seconds")]
        public int ChangeBeforeEndSeconds { get; set; } = 10;
    }
}
