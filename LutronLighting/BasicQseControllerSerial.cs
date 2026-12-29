using Crestron.SimplSharp;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using goblin_tools.GenericEventArgs;
using goblin_tools.Logging;
using goblin_tools.Logging.LoggingTypes;
using goblin_tools.SerialComs;
using GoblinHardware.Communication;
using GoblinHardware.LightingDevices;

namespace LutronLighting;

public class BasicQseControllerSerial : ILightingDevice, IDisposable, ISerialDevice
{
	private const string CmdRegex = @"(?<prompt>QSE>)*~(?<command>\w+),(?<id>.+),(?<component>\d+),(?<action>\d+),(?<data>[\w\.]+)\r\n*(?<prompt>QSE>)*";
	private const string LoginRx = "login:";
	private const int RxTimeoutLength = 3000;
	private const string LoginSuccessRx = "connection established\r\n";
	private const string LoginFailRx = @"login incorrect[\r\n]+";
	private readonly Dictionary<int, Action<GroupCollection>> _baseActionHandlers;
	private readonly Dictionary<string, LightingItem> _scenes;
	private readonly Dictionary<string, LightingZoneItem> _zones;
	private ISerialPort? _port;
	private CTimer? _rxTimer;
	private bool _disposed;
	private string _userName = string.Empty;
	private int _componentNumber;
	private int _reconnectAttempts;

	public BasicQseControllerSerial()
	{
		_scenes = new Dictionary<string, LightingItem>();
		_zones = new Dictionary<string, LightingZoneItem>();
		_baseActionHandlers = new Dictionary<int, Action<GroupCollection>>
		{
			{ 7, HandleSceneResponse }
		};
	}

	~BasicQseControllerSerial()
	{
		Dispose(false);
	}

	public void SetSerialControlPort(ISerialPort port)
	{
		Logger.Debug(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Avr,
			Id,
			$"SetSerialControlPort() - {port.Id}");
		
		_port = port;
	}


	/// <inheritdoc/>
	public event EventHandler<GenericSingleEventArgs<string>>? ActiveSceneChanged;

	/// <inheritdoc/>
	public event EventHandler<GenericSingleEventArgs<string>>? ZoneLoadChanged;

	/// <inheritdoc/>
	public event EventHandler<GenericSingleEventArgs<string>>? ConnectionChanged;

	/// <inheritdoc/>
	public string Id { get; private set; } = string.Empty;

	/// <inheritdoc/>
	public bool IsInitialized { get; private set; }

	/// <inheritdoc/>
	public bool IsOnline { get; private set; }

	/// <inheritdoc/>
	public string Label { get; private set; } = string.Empty;

	/// <inheritdoc />
	public string Manufacturer { get; set; } = "Lutron";

	/// <inheritdoc />
	public string Model { get; set; } = "QSE Controller";

	/// <inheritdoc/>
	public ReadOnlyCollection<string> SceneIds
	{
		get
		{
			List<string> keys = [];
			foreach (var key in _scenes.Keys)
			{
				keys.Add(key);
			}

			return new ReadOnlyCollection<string>(keys);
		}
	}

	/// <inheritdoc/>
	public ReadOnlyCollection<string> ZoneIds
	{
		get
		{
			List<string> keys = [];
			foreach (var key in _zones.Keys)
			{
				keys.Add(key);
			}

			return new ReadOnlyCollection<string>(keys);
		}
	}

	/// <inheritdoc/>
	public string ActiveSceneId { get; private set; } = string.Empty;

	/// <inheritdoc/>
	public void AddScene(string id, string label, int index)
	{
		if (
			!CheckString("AddScene", id, false) ||
			!CheckString("AddScene", label, false) ||
			!CheckInt("AddScene", index, 0, 1000, "index"))
		{
			return;
		}
		
		Logger.Debug(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			$"AddScene({id}, {label}, {index})");

		if (_scenes.ContainsKey(id))
		{
			Logger.Warn(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"AddScene()  - scene with ID {id} already exists. Replacing...");
			_scenes[id] = new LightingItem() { Id = id, Index = index, Label = label };
		}
		else
		{
			_scenes.Add(id, new LightingItem() { Id = id, Index = index, Label = label });
		}

	}

	/// <inheritdoc/>
	public void AddZone(string id, string label, int index)
	{
		if (
			!CheckString("AddZone", id, false) ||
			!CheckString("AddZone", label, false) ||
			!CheckInt("AddZone", index, 0, 1000, "index"))
		{
			return;
		}

		if (_zones.ContainsKey(id))
		{
			Logger.Warn(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"AddZone()  - zone with ID {id} already exists. Replacing...");
			_zones[id] = new LightingZoneItem() { Id = id, Index = index, Label = label, Level = 0 };
		}
		else
		{
			_zones.Add(id, new LightingZoneItem() { Id = id, Index = index, Label = label, Level = 0 });
		}
	}

	/// <inheritdoc/>
	public int GetZoneLoad(string id)
	{
		if (!CheckString("GetZoneLoad", id, false))
		{
			return 0;
		}

		if (_zones.TryGetValue(id, out var found))
		{
			return found.Level;
		}

		return 0;
	}

	/// <inheritdoc/>
	public void Initialize(
		string hostName,
		int port,
		string id,
		string label,
		string userName,
		string password,
		List<string> tags)
	{
		if (_port == null)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				id,
				$"Initialized() - call SetSerialControlPort() first."
			);
			
			return;
		}
		
		IsInitialized = false;

		if (!CheckString("BasicQscController.Initialize", hostName, false) ||
		    !CheckString("BasicQscController.Initialize", label, false) ||
		    !CheckString("BasicQscController.Initialize", userName, true) ||
		    !CheckString("BasicQscController.Initialize", password, true) ||
		    !CheckInt("BasicQscController.Initialize", port, 0, 23, "port"))
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"Initialize() - initialize failed.");
			return;
		}

		_reconnectAttempts = 0;
		ParseComponentId(tags);
		Id = id;
		Label = label;
		_userName = userName;

		SubscribeClient();
		_port?.Enable();
		
		IsInitialized = true;
		NotifyOnlineStatus();
	}

	/// <inheritdoc/>
	public void RecallScene(string id)
	{
		if (!CheckInit("RecallScene") || !CheckString("RecallScene", id, false))
		{
			return;
		}

		if (!IsOnline)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				"RecallScene() - Client not connected.");
			return;
		}

		if (_scenes.TryGetValue(id, out var found))
		{
			Logger.Debug(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"RecallScene({id})");
			
			Send($"#DEVICE,{Id},{_componentNumber},7,{found.Index}\r\n");
		}
	}

	/// <inheritdoc/>
	public void SetZoneLoad(string id, int loadLevel)
	{
		// TODO: BasicQseController.SetZoneLoad()
		Logger.Warn(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			"SetZoneLoad() - output load control not supported.");
	}

	/// <inheritdoc/>
	public void Connect()
	{
		if (!IsInitialized)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				"BasicQscControllerSerial",
				"Connect() - Call Initialize() first.");
			return;
		}
		
		IsOnline = true;
		NotifyOnlineStatus();
		SendSceneQuery();
	}

	/// <inheritdoc/>
	public void Disconnect()
	{
		DisposeRxTimer();
		if (!IsOnline || !IsInitialized) return;
		_port?.Disable();
		IsOnline = false;
		NotifyOnlineStatus();
	}

	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	private void SubscribeClient()
	{
		if (_port == null) return;
		_port.StringDataReceived += Client_RxReceived;
	}

	private void UnsubscribeClient()
	{
		if (_port == null) return;
		_port.StringDataReceived -= Client_RxReceived;
		_port.Disable();
	}
	
	private void Dispose(bool disposing)
	{
		if (_disposed) return;
		if (disposing)
		{
			UnsubscribeClient();
			DisposeRxTimer();
		}

		_disposed = true;
	}

	private void RxTimeoutHandler(object? obj)
	{
		Logger.Error(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			$"no response  to a command. Starting reconnect sequence...");
		
		_reconnectAttempts++;
		if (_reconnectAttempts <= 5) return;
		Disconnect();
		Connect();
	}

	private void SendSceneQuery()
	{
		Send($"?DEVICE,{Id},{_componentNumber},7\r\n");
	}

	private void Send(string cmd)
	{
		if (_rxTimer is { Disposed: false })
		{
			_rxTimer.Dispose();
			_rxTimer = null;
		}

		_rxTimer = new CTimer(RxTimeoutHandler, RxTimeoutLength);

		Logger.Debug(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			$"Sending command {cmd}");
		
		_port?.Send(cmd);
	}
	
	private void Client_RxReceived(object? sender, GenericSingleEventArgs<string> e)
	{
		DisposeRxTimer();
		
		Logger.Debug(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			$"Client response received: {e.Arg}");

		if (e.Arg.Contains(LoginRx))
		{
			_port?.Send($"{_userName}\r\n");
			return;
		}
		
		if (e.Arg.Contains(LoginSuccessRx))
		{
			Logger.Debug(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"Successfully logged in. Sending scene query...");
			
			SendSceneQuery();
			return;
		}
		
		if (e.Arg.Contains(LoginFailRx))
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"Login attempt failed.");
			
			return;
		}

		var responses = e.Arg.Split('\n');
		foreach (var rx in responses)
		{
			var cmdMatch = new Regex(CmdRegex).Match(rx);
			if (cmdMatch.Success)
			{
				switch (cmdMatch.Groups["command"].Value)
				{
					case "DEVICE":
						HandleDeviceRx(cmdMatch.Groups);
						break;
					case "OUTPUT":
						Logger.Debug(
							LogServiceTypes.Hardware,
							LogDeviceTypes.Lighting,
							Id,
							$"Output response received.");
						break;
					case "Error":
						Logger.Debug(
							LogServiceTypes.Hardware,
							LogDeviceTypes.Lighting,
							Id,
							$"Error response received.");
						break;
				}
			}
		}
	}

	private void HandleDeviceRx(GroupCollection regexGroups)
	{
		Logger.Debug(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			Id,
			$"Device response received.");
		
		try
		{
			var component = int.Parse(regexGroups["component"].Value);
			if (component == _componentNumber)
			{
				Logger.Debug(
					LogServiceTypes.Hardware,
					LogDeviceTypes.Lighting,
					Id,
					"Base component RX received.");
				
				var actionId = int.Parse(regexGroups["action"].Value);
				if (_baseActionHandlers.TryGetValue(actionId, out var handler))
				{
					handler.Invoke(regexGroups);
				}
			}
			else
			{
				HandleZoneResponse(regexGroups);
			}
		}
		catch (Exception e)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				e);
		}
	}

	private void HandleSceneResponse(GroupCollection regexGroups)
	{
		try
		{
			int newScene = int.Parse(regexGroups["data"].Value);
			foreach (var kvp in _scenes)
			{
				if (kvp.Value.Index == newScene)
				{
					ActiveSceneId = kvp.Key;
					var temp = ActiveSceneChanged;
					temp?.Invoke(this, new GenericSingleEventArgs<string>(ActiveSceneId));

					break;
				}
			}
		}
		catch (Exception e)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"HandleSceneResponse() - Failed to parse new scene id: {e.Message}");
		}
	}

	private void HandleZoneResponse(GroupCollection regexGroups)
	{
		try
		{
			int index = int.Parse(regexGroups["component"].Value);
			int load = (int)float.Parse(regexGroups["data"].Value);
			foreach (var kvp in _zones)
			{
				if (kvp.Value.Index == index)
				{
					kvp.Value.Level = load;
					var temp = ZoneLoadChanged;
					temp?.Invoke(this, new GenericSingleEventArgs<string>(kvp.Value.Id));

					return;
				}
			}
		}
		catch (Exception e)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"HandleZoneResponse() - Failed to parse lighting zone response: {e.Message}");
		}
	}

	private void DisposeRxTimer()
	{
		_rxTimer?.Dispose();
		_rxTimer = null;
	}

	private bool CheckInit(string methodName)
	{
		if (!IsInitialized)
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				Id,
				$"{methodName}() -  Device not initialized.");
		}

		return IsInitialized;
	}

	private static bool CheckString(string methodName, string argument, bool allowEmpty)
	{
		if (allowEmpty || !string.IsNullOrEmpty(argument)) return true;
		var allowNullMessage = allowEmpty ? "null" : "null or empty.";
		
		Logger.Error(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			nameof(CheckString),
			$"{methodName}() - argument {argument} cannot be {allowNullMessage}.");
		
		return false;

	}

	private static bool CheckInt(string methodName, int argument, int min, int max, string argName)
	{
		if (argument >= min && argument <= max) return true;
		Logger.Error(
			LogServiceTypes.Hardware,
			LogDeviceTypes.Lighting,
			nameof(CheckInt),
			$"{methodName}() - argument {argument} ({argName}) cannot be less than {min} or greater than {max}.");
		
		return false;

	}

	private void ParseComponentId(List<string> tags)
	{
		var componentTag = tags.FirstOrDefault(x => x.Contains("component-"));
		if (componentTag != null)
		{
			try
			{
				var values = componentTag.Split('-');
				if (values.Length > 1)
				{
					_componentNumber = int.Parse(values[1]);
				}
			}
			catch (Exception e)
			{
				Logger.Error(
					LogServiceTypes.Hardware,
					LogDeviceTypes.Lighting,
					nameof(ParseComponentId),
					$"ParseComponentId() - failed to parse tags for component ID: {componentTag}: {e.Message}");
				_componentNumber = 141;
			}
		}
		else
		{
			Logger.Error(
				LogServiceTypes.Hardware,
				LogDeviceTypes.Lighting,
				nameof(ParseComponentId),
				"no 'component-[ID NUMBER] tag in collection. Unable to set component ID.");
		}
	}

	private void NotifyOnlineStatus()
	{
		var temp = ConnectionChanged;
		temp?.Invoke(this, new  GenericSingleEventArgs<string>(Id));
	}
}