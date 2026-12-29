using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using goblin_tools.GenericEventArgs;
using goblin_tools.Logging;
using goblin_tools.Logging.LoggingTypes;
using goblin_tools.SerialComs;
using GoblinHardware.BaseDevice;
using GoblinHardware.Communication;
using GoblinHardware.LightingDevices;

namespace ILumensLighting;

/// <summary>
/// Control plugin for an iLumen SI-2 lighting controller. This plugin only supports one control area.
/// </summary>
public class Si2LightingControllerSerial : BaseDevice, ILightingDevice, ISerialDevice, IDisposable
{
    private const int TimerLength = 15000;
    // private const string RxPattern = @"@(?<command>\w\w)(?<channel>\d+):A(?<area>\d+):*(?<data>.*)*";
    private const string SceneRxPattern = @"@RE(?<scene>\d+):A(?<area>\d+).*";
    private const string LevelRxPattern = @"@RL(?<index>\d+):A(?<area>\d+):L(?<level>\d+).*";
    private readonly Dictionary<string, Si2LightingItem> _scenes = [];
    private readonly Dictionary<string, Si2LightingZone> _zones = [];

    private bool _disposed;
    private ISerialPort? _serialPort;
    private CTimer? _pollTimer;
    private CTimer? _rxTimer;

    public Si2LightingControllerSerial()
    {
        Manufacturer = "ILumens";
        Model = "SI-2";
    }

    ~Si2LightingControllerSerial()
    {
        Dispose(false);
    }

    public event EventHandler<GenericSingleEventArgs<string>>? ZoneLoadChanged;
    public event EventHandler<GenericSingleEventArgs<string>>? ActiveSceneChanged;

    public ReadOnlyCollection<string> ZoneIds { get; } = new([]);
    public ReadOnlyCollection<string> SceneIds { get; } = new([]);
    public string ActiveSceneId { get; private set; } = string.Empty;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public void SetSerialControlPort(ISerialPort port)
    {
        _serialPort = port;
    }

    public void Initialize(string hostName, int port, string id, string label, string userName, string password,
        List<string> tags)
    {
        IsInitialized = false;

        if (_serialPort == null)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                nameof(Si2LightingControllerSerial),
                $"Initialize() - call SetSerialControlPort() first.");
            return;
        }

        Id = id;
        Label = label;
        SubscribeToSerialPort();
        IsInitialized = true;
    }

    public void AddZone(string id, string label, int index)
    {
        if (_zones.ContainsKey(id))
        {
            Logger.Warn(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                Id,
                $"AddZone()  - zone with ID {id} already exists. Replacing...");
            _zones[id] = new Si2LightingZone() { Id = id, Index = index, Label = label, Level = 0 };
        }
        else
        {
            _zones.Add(id, new Si2LightingZone() { Id = id, Index = index, Label = label, Level = 0 });
        }
    }

    public void AddScene(string id, string label, int index)
    {
        if (_scenes.ContainsKey(id))
        {
            Logger.Warn(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                Id,
                $"AddScene()  - zone with ID {id} already exists. Replacing...");
            _scenes[id] = new Si2LightingItem() { Id = id, Index = index, Label = label };
        }
        else
        {
            _scenes.Add(id, new Si2LightingItem() { Id = id, Index = index, Label = label });
        }
    }

    public void RecallScene(string id)
    {
        if (!IsOnline) return;
        if (!_scenes.TryGetValue(id, out var scene)) return;
        var cmd = $"@SS{scene.Index:D3}:A001:F005\r";
        Send(cmd);

    }

    public void SetZoneLoad(string id, int loadLevel)
    {
        if (!IsOnline) return;
        if (loadLevel is < 0 or > 100)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                Id,
                $"SetZoneLoad() - zone load level {loadLevel} is out of range (0-100)."
            );
            return;
        }

        if (!_zones.TryGetValue(id, out var zone)) return;
        var cmdLevel = loadLevel == 100 ? "FF" : $"{loadLevel:D2}";
        var cmd = $"@SC{zone.Index:D3}:A001:L{cmdLevel}:F005\r";
        Send(cmd);
    }

    public int GetZoneLoad(string id)
    {
        return _zones.TryGetValue(id, out var zone) ? zone.Level : 0;
    }

    public override void Connect()
    {
        if (!IsInitialized)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                nameof(Si2LightingControllerSerial),
                $"Connect() - call Initialize() first.");

            return;
        }

        _serialPort?.Enable();
        QueryState();
        StartPollTimer();
    }

    public override void Disconnect()
    {
        if (!IsInitialized)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                nameof(Si2LightingControllerSerial),
                $"Disconnect() - call Initialize() first.");

            return;
        }

        StopPollTimer();
        _serialPort?.Disable();
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            StopPollTimer();
            _rxTimer?.Dispose();
            UnsubscribeToSerialPort();
            _serialPort?.Disable();
            _serialPort = null;
        }

        _disposed = true;
    }

    private void SubscribeToSerialPort()
    {
        if (_serialPort == null) return;
        _serialPort.EnableStatusChanged += SerialPortOnEnableStatusChanged;
        _serialPort.StringDataReceived += OnStringDataReceived;
    }

    private void UnsubscribeToSerialPort()
    {
        if (_serialPort == null) return;
        _serialPort.EnableStatusChanged -= SerialPortOnEnableStatusChanged;
        _serialPort.StringDataReceived -= OnStringDataReceived;
    }

    private void Send(string cmd)
    {
        if (_rxTimer is { Disposed: false })
        {
            _rxTimer.Dispose();
        }

        Logger.Debug(
            LogServiceTypes.Hardware,
            LogDeviceTypes.Lighting,
            Id,
            $"Send() - {cmd}");

        _rxTimer = new CTimer(RxTimeoutHandler, TimerLength);
        _serialPort?.Send(cmd);
    }

    private void RxTimeoutHandler(object? _)
    {
        Logger.Error(
            LogServiceTypes.Hardware,
            LogDeviceTypes.Lighting,
            Id,
            $"No response from device.");

        IsOnline = false;
        NotifyOnlineStatus();
        _rxTimer?.Dispose();
        _rxTimer = null;
    }

    private void OnStringDataReceived(object? sender, GenericSingleEventArgs<string> e)
    {
        _rxTimer?.Dispose();
        _rxTimer = null;
        if (!IsOnline)
        {
            IsOnline = true;
            NotifyOnlineStatus();
        }

        Logger.Debug(
            LogServiceTypes.Hardware,
            LogDeviceTypes.Lighting,
            Id,
            $"Rx received: {e.Arg}");

        var result = Regex.Match(e.Arg, SceneRxPattern);
        if (result.Success)
        {
            HandleSceneResponse(e.Arg);
            return;
        }

        // not scene response, try level RX
        result = Regex.Match(e.Arg, LevelRxPattern);
        if (result.Success)
        {
            HandleLevelResponse(e.Arg);
            return;
        }

        // unsuported response
        Logger.Error(
                    LogServiceTypes.Hardware,
                    LogDeviceTypes.Lighting,
                    Id,
                    $"Unknown response type received: {result.Groups["command"].Value}.");
    }

    private void SerialPortOnEnableStatusChanged(object? sender, EventArgs e)
    {
        IsOnline = _serialPort?.IsEnabled ?? false;
        NotifyOnlineStatus();
    }

    private void QueryState()
    {
        Send("@RS001\r");
        foreach (var zone in _zones.Values)
        {
            Send($"@RC{zone.Index:D3}:A001\r");
        }
    }

    private void StartPollTimer()
    {
        if (_pollTimer == null)
        {
            _pollTimer = new CTimer(PollTimeHandler, TimerLength);
        }
        else
        {
            _pollTimer.Reset(TimerLength);
        }
    }

    private void StopPollTimer()
    {
        if (_pollTimer == null) return;
        _pollTimer.Dispose();
        _pollTimer = null;
    }

    private void PollTimeHandler(object? _)
    {
        QueryState();
        if (_pollTimer != null && !_disposed)
        {
            _pollTimer.Reset(TimerLength);
        }
    }

    private void HandleSceneResponse(string data)
    {
        Logger.Debug(
            LogServiceTypes.Hardware,
            LogDeviceTypes.Lighting,
            Id,
            $"HandleSceneResponse() - {data}");

        try
        {
            var result = Regex.Match(data, SceneRxPattern);
            if (!result.Success)
            {
                Logger.Error(
                    LogServiceTypes.Hardware,
                    LogDeviceTypes.Lighting,
                    Id,
                    $"Unknown scene response from device: {data}.");
                return;
            }

            var sceneIndex = int.Parse(result.Groups["scene"].Value);
            var scene = _scenes.Values.FirstOrDefault(x => x.Index == sceneIndex);
            if (scene == null)
            {
                Logger.Error(
                    LogServiceTypes.Hardware,
                    LogDeviceTypes.Lighting,
                    Id,
                    $"HandleSceneResponse() - No scene with hardware index {sceneIndex}");
                return;
            }

            ActiveSceneId = scene.Id;
            ActiveSceneChanged?.Invoke(this, new GenericSingleEventArgs<string>(scene.Id));
        }
        catch (Exception e)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                Id,
                $"HandleSceneResponse() - failed to parse response data - {e.Message}.");
        }
    }

    private void HandleLevelResponse(string data)
    {
        Logger.Debug(
            LogServiceTypes.Hardware,
            LogDeviceTypes.Lighting,
            Id,
            $"HandleLevelResponse() - {data}");

        try
        {
            var result = Regex.Match(data, LevelRxPattern);
            if (!result.Success)
            {
                Logger.Error(
                    LogServiceTypes.Hardware,
                    LogDeviceTypes.Lighting,
                    Id,
                    $"Unknown level response from device: {data}.");
                return;
            }
            var levelIndex = int.Parse(result.Groups["index"].Value);
            var zone = _zones.Values.FirstOrDefault(x => x.Index == levelIndex);
            if (zone == null) return;

            zone.Level = result.Groups["level"].Value == "FF" ? 100 : int.Parse(result.Groups["level"].Value);
            var handler = ZoneLoadChanged;
            handler?.Invoke(this, new GenericSingleEventArgs<string>(zone.Id));
        }
        catch (Exception e)
        {
            Logger.Error(
                LogServiceTypes.Hardware,
                LogDeviceTypes.Lighting,
                Id,
                $"HandleLevelResponse() - failed to parse response data - {e.Message}.");
        }
    }
}