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
    public override string ModuleVersion => "1.3.0";
    public override string ModuleAuthor => "JekProGamer";
    public override string ModuleDescription => "Cycles through configured CS2 Workshop maps using a map time limit.";

    private string[] _maps = Array.Empty<string>();
    private string _currentMap = string.Empty;
    private bool _switching;
    private int _mapTimeLimitMinutes = 20;
    private DateTime _mapEndTimeUtc;
    private Timer? _mapTimer;
    private readonly List<Timer> _notificationTimers = new();

    public override void Load(bool hotReload)
    {
        LoadConfig();
        LoadMapList();

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        AddCommand("css_maptime", "Shows the time remaining until the next map change.", OnMapTimeCommand);

        Logger.LogInformation("MapChose loaded. Maps: {Count}; map time limit: {Minutes} minutes.",
            _maps.Length, _mapTimeLimitMinutes);
    }

    private void OnMapStart(string mapName)
    {
        StopTimers();

        _currentMap = mapName;
        _switching = false;
        _mapEndTimeUtc = DateTime.UtcNow.AddMinutes(_mapTimeLimitMinutes);

        Logger.LogInformation("MapChose: map {Map} started. Next map change in {Minutes} minutes.",
            _currentMap, _mapTimeLimitMinutes);

        if (_maps.Length < 2)
        {
            _mapEndTimeUtc = default;
            Logger.LogError("MapChose: maplist.txt must contain at least 2 valid, unique map names. Map timer was not started.");
            return;
        }

        ScheduleNotifications();

        _mapTimer = AddTimer(_mapTimeLimitMinutes * 60.0f, ChangeToNextMap, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ScheduleNotifications()
    {
        var totalSeconds = _mapTimeLimitMinutes * 60;

        // Each notice is scheduled relative to the map end time. A notice whose
        // threshold equals the full map duration is displayed as the map starts.
        var notices = new (int SecondsBeforeChange, string Text)[]
        {
            (300, "5 минут"),
            (60, "1 минуту"),
            (30, "30 секунд"),
            (10, "10 секунд")
        };

        foreach (var notice in notices)
        {
            if (totalSeconds < notice.SecondsBeforeChange)
                continue;

            var delaySeconds = totalSeconds - notice.SecondsBeforeChange;
            var capturedText = notice.Text;

            var timer = AddTimer(delaySeconds, () =>
            {
                PrintMapMessage($"До смены карты осталось {ChatColors.Green}{capturedText}{ChatColors.White}.");
            }, TimerFlags.STOP_ON_MAPCHANGE);

            _notificationTimers.Add(timer);
        }
    }

    private void OnMapTimeCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !player.IsValid)
            return;

        if (_mapEndTimeUtc == default)
        {
            player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Таймер смены карты ещё не запущен.");
            return;
        }

        var remaining = _mapEndTimeUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero || _switching)
        {
            player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] Смена карты уже выполняется.");
            return;
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        var time = TimeSpan.FromSeconds(seconds);
        var formatted = time.TotalHours >= 1
            ? $"{(int)time.TotalHours} ч. {time.Minutes} мин."
            : time.TotalMinutes >= 1
                ? $"{(int)time.TotalMinutes} мин. {time.Seconds} сек."
                : $"{time.Seconds} сек.";

        player.PrintToChat($"{ChatColors.White} [{ChatColors.Orange} Rez{ChatColors.Red} Top{ChatColors.White}.cc] До смены карты осталось {ChatColors.Green}{formatted}{ChatColors.White}.");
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

        foreach (var timer in _notificationTimers)
            timer.Kill();

        _notificationTimers.Clear();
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

        // If the server is running a map that is not in maplist.txt, avoid
        // selecting that same map when it happens to be the first list entry.
        if (string.Equals(nextMap, _currentMap, StringComparison.OrdinalIgnoreCase))
            nextMap = _maps[(nextIndex + 1) % _maps.Length];

        _switching = true;

        Logger.LogInformation("MapChose: time limit reached. Changing map from {Current} to {Next}.",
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
                Logger.LogError("MapChose: map_timelimit must be between 1 and 1440 minutes. Using default 20.");
                _mapTimeLimitMinutes = 20;
                return;
            }

            _mapTimeLimitMinutes = config.MapTimeLimit;
        }
        catch (Exception ex)
        {
            Logger.LogError("MapChose: failed to read mapchose.json: {Error}. Using default 20 minutes.", ex.Message);
            _mapTimeLimitMinutes = 20;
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
        [JsonPropertyName("map_timelimit")]
        public int MapTimeLimit { get; set; } = 20;
    }
}
