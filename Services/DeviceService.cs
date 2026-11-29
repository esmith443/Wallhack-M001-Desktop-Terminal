using System.Windows.Threading;
using WallhackTerminal.Protocol;

namespace WallhackTerminal.Services;

public sealed class DeviceService : IDisposable
{
    readonly Dispatcher _ui;
    readonly Timer _scanTimer;
    volatile MouseClient? _client;
    volatile bool _paused;
    volatile bool _attaching;
    int _scanning;
    bool _hydrating;
    DateTime _lastProbe = DateTime.MinValue;
    bool _batteryReading, _linkChecking, _confirmBattery, _hasRawBattery;
    int? _rawMouse, _rawDock;
    int _pollSlot, _pollMisses;
    DateTime _dockNoticesFrom;
    static readonly TimeSpan PollSlot = TimeSpan.FromSeconds(3), NoticeQuiet = TimeSpan.FromSeconds(10);
    const int MissesBeforeBackoff = 3, BackoffSlots = 10;
    readonly Dictionary<SettingId, int> _confirmed = new();
    readonly Dictionary<SettingId, CancellationTokenSource> _pendingWrites = new();

    public MouseState State { get; } = new();
    public BatteryMonitor Battery { get; } = new();
    public bool Paused => _paused;
    public bool WindowVisible { get; set; }

    public bool TrafficEnabled { get; set; }

    public event Action? StateChanged;
    public event Action<HardwareChange>? HardwareChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<string, bool>? Traffic;
    public event Action<double>? MotionSpeed;
    public event Action<string, bool>? Status;
    public event Action? BatteryUpdated;
    public event Action<bool>? DockBatterySwapped;

    public DeviceService(Dispatcher ui)
    {
        _ui = ui;
        _scanTimer = new Timer(_ => Scan(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() => _scanTimer.Change(TimeSpan.Zero, PollSlot);

    void Post(Action action) => _ui.BeginInvoke(action);

    void Changed() => StateChanged?.Invoke();

    void Report(string message, bool error = false)
    {
        if (error) Log.Info("device: " + message);
        Status?.Invoke(message, error);
    }

    void Scan()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var client = _client;
            if (client is null)
            {
                if (_paused || _attaching) return;
                var opened = MouseClient.TryOpen(out var status);
                if (opened is null)
                {
                    Post(() =>
                    {
                        if (_client is not null || State.ReceiverStatus == status) return;
                        State.ReceiverStatus = status;
                        Changed();
                    });
                    return;
                }
                _attaching = true;
                Post(() => Attach(opened));
            }
            else
            {
                Post(() =>
                {
                    MaybeProbe();
                    MaybePollStatus();
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error("scan failed", ex);
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    void Attach(MouseClient client)
    {
        _attaching = false;
        if (_client is not null || _paused)
        {
            client.Dispose();
            return;
        }
        _client = client;
        client.RanksReported += (dpi, poll) => Post(() =>
        {
            if (State.MouseLinked != true || (dpi == State.DpiRank && poll == State.PollRank)) return;
            _ = VerifyRanksAsync(client);
        });
        client.MotionSpeedReported += speed => Post(() => MotionSpeed?.Invoke(speed));
        client.Disconnected += ex => Post(() => Detach(client, ex));
        client.ReportReceived += (id, data) =>
        {
            if (TrafficEnabled) Post(() => Traffic?.Invoke($"R{id} {Convert.ToHexString(Trim(data))}", false));
        };
        client.ReportSent += payload =>
        {
            if (TrafficEnabled) Post(() => Traffic?.Invoke($"W4 {Convert.ToHexString(Trim(payload))}", true));
        };

        State.Reset();
        ResetBattery();
        State.ReceiverConnected = true;
        State.ReceiverStatus = "CONNECTED";
        State.ReceiverRevision = client.OpenInterfaces.Select(i => (int)i.Revision).FirstOrDefault(r => r > 0) is int rev and > 0 ? rev : null;
        Log.Info("attached: " + string.Join(" | ", client.OpenInterfaces.Select(i =>
            $"{i.UsagePage:X4}/{i.Usage:X2} in{i.InputReportLength} out{i.OutputReportLength}")) + $" | usb rev {State.ReceiverRevision}");
        Changed();
        ConnectionChanged?.Invoke(true);
        _ = HydrateAsync(client);
    }

    static byte[] Trim(byte[] data)
    {
        int n = data.Length;
        while (n > 8 && data[n - 1] == 0) n--;
        return data.AsSpan(0, n).ToArray();
    }

    void Detach(MouseClient client, Exception? ex)
    {
        if (_client != client) return;
        _client = null;
        client.Dispose();
        foreach (var pending in _pendingWrites.Values) pending.Cancel();
        _pendingWrites.Clear();
        _confirmed.Clear();
        Battery.Record(null, null);
        State.Reset();
        ResetBattery();
        State.ReceiverStatus = _paused ? "DISCONNECTED" : "RECEIVER REMOVED";
        if (ex is not null) Log.Info("detached: " + ex.Message);
        Changed();
        ConnectionChanged?.Invoke(false);
    }

    public void Disconnect()
    {
        _paused = true;
        if (_client is { } client) Detach(client, null);
        State.ReceiverStatus = "DISCONNECTED";
        Changed();
    }

    public void Reconnect()
    {
        _paused = false;
        State.ReceiverStatus = "SCANNING";
        Changed();
        ThreadPool.QueueUserWorkItem(_ => Scan());
    }

    void MaybeProbe()
    {
        if (_client is not { } client || State.Hydrated || _hydrating || State.MouseLinked != true) return;
        if (DateTime.UtcNow - _lastProbe > TimeSpan.FromSeconds(20)) _ = HydrateAsync(client);
    }

    public Task RefreshAsync() => _client is { } client ? HydrateAsync(client, force: true) : Task.CompletedTask;

    public Task RefreshBatteryAsync()
    {
        _confirmBattery = true;
        return Task.CompletedTask;
    }

    void MaybePollStatus()
    {
        if (_client is not { } client || _hydrating || !State.ReceiverConnected || _batteryReading || _linkChecking) return;
        _pollSlot++;
        if (_pollMisses >= MissesBeforeBackoff && _pollSlot % BackoffSlots != 0) return;
        if (_confirmBattery || _pollSlot % 2 == 0)
        {
            _confirmBattery = false;
            _ = ReadBatteryAsync(client);
        }
        else _ = CheckLinkAsync(client);
    }

    void PollAnswered() => _pollMisses = 0;

    void PollMissed()
    {
        if (++_pollMisses != MissesBeforeBackoff) return;
        Log.Info("receiver not answering, polling every 30 s");
        State.MouseLinked = null;
        State.MouseBattery = State.DockBattery = null;
        State.BatteryUpdated = null;
        _hasRawBattery = false;
        Changed();
    }

    async Task CheckLinkAsync(MouseClient client)
    {
        if (_linkChecking) return;
        _linkChecking = true;
        try
        {
            bool? linked = await client.CheckConnectionAsync();
            if (_client != client) return;
            PollAnswered();
            if (linked is not bool now || State.MouseLinked == now) return;
            bool cameBack = now && State.MouseLinked == false;
            _dockNoticesFrom = DateTime.UtcNow + NoticeQuiet;
            if (State.MouseLinked is not null) Log.Info(now ? "mouse link up" : "mouse link down");
            State.MouseLinked = now;
            if (!now) State.MouseResponding = false;
            else if (State.Hydrated) State.MouseResponding = true;
            Changed();
            if (now && !State.Hydrated) _ = HydrateAsync(client);
            else if (cameBack) _ = ResyncAsync(client);
        }
        catch (MouseTimeoutException) when (_client == client)
        {
            PollMissed();
        }
        catch (Exception ex) when (ex is MouseTimeoutException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("link check failed", ex);
        }
        finally
        {
            _linkChecking = false;
        }
    }

    async Task ReadBatteryAsync(MouseClient client)
    {
        if (_batteryReading) return;
        _batteryReading = true;
        try
        {
            var reading = await client.ReadBatteryAsync();
            if (_client != client) return;
            PollAnswered();
            if (reading is not null) OnBatteryReading(reading);
        }
        catch (MouseTimeoutException) when (_client == client)
        {
            PollMissed();
        }
        catch (Exception ex) when (ex is MouseTimeoutException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("battery read failed", ex);
        }
        finally
        {
            _batteryReading = false;
        }
    }

    void ResetBattery()
    {
        _hasRawBattery = _confirmBattery = false;
        _rawMouse = _rawDock = null;
        _pollMisses = 0;
        _dockNoticesFrom = DateTime.UtcNow + NoticeQuiet;
    }

    void OnBatteryReading(BatteryReading reading)
    {
        bool mouseRepeated = _hasRawBattery && reading.Mouse == _rawMouse;
        bool dockRepeated = _hasRawBattery && reading.Dock == _rawDock;
        _rawMouse = reading.Mouse;
        _rawDock = reading.Dock;
        _hasRawBattery = true;

        bool first = State.BatteryUpdated is null;
        bool mouseNew = first || reading.Mouse != State.MouseBattery;
        bool dockNew = first || reading.Dock != State.DockBattery;
        if ((mouseNew && !mouseRepeated) || (dockNew && !dockRepeated)) _confirmBattery = true;
        if (first && !(mouseRepeated && dockRepeated)) return;

        bool mouseChanged = mouseNew && mouseRepeated;
        bool dockChanged = dockNew && dockRepeated;
        int? oldDock = State.DockBattery;
        if (mouseChanged) State.MouseBattery = reading.Mouse;
        if (dockChanged) State.DockBattery = reading.Dock;
        State.BatteryUpdated = DateTime.Now;
        Battery.Record(State.MouseLinked == false ? null : State.MouseBattery, State.DockBattery);
        if (!mouseChanged && !dockChanged) return;
        Changed();
        BatteryUpdated?.Invoke();

        string raw = $"(raw {reading.Raw})";
        if (first)
        {
            Log.Info($"battery: mouse {State.MouseBattery?.ToString() ?? "none"}, dock {State.DockBattery?.ToString() ?? "none"} {raw}");
            return;
        }
        if (!dockChanged || (oldDock is null) == (reading.Dock is null)) return;
        Log.Info((reading.Dock is null ? "dock battery removed" : $"dock battery inserted ({reading.Dock}%)") + $" {raw}");
        if (State.MouseLinked == true && DateTime.UtcNow >= _dockNoticesFrom) DockBatterySwapped?.Invoke(reading.Dock is not null);
    }

    async Task HydrateAsync(MouseClient client, bool force = false)
    {
        if (_hydrating) return;
        _hydrating = true;
        _lastProbe = DateTime.UtcNow;
        bool firstTry = State.MouseResponding is null;
        try
        {
            if (firstTry) await Task.Delay(300);
            try
            {
                State.Versions = await client.ReadVersionsAsync(firstTry || force ? 3 : 1);
                bool? linked = await client.CheckConnectionAsync(2);
                State.MouseLinked = linked;
                State.MouseResponding = linked != false;
            }
            catch (MouseTimeoutException)
            {
                if (_client != client) return;
                State.MouseResponding = false;
            }
            if (State.MouseResponding != true)
            {
                Changed();
                return;
            }
            State.Busy = true;
            Changed();

            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.ReportEsb, 1);
                if (d.Length > 0 && d[0] <= M001.MaxRank) State.PollRank = d[0];
            });
            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.DpiRank, 1);
                if (d.Length > 0 && d[0] <= M001.MaxRank) State.DpiRank = d[0];
            });
            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.Dpi8Block, 9);
                if (M001.DecodeSetting(SettingId.Dpi, d) is int dpi) Confirm(SettingId.Dpi, dpi);
            });
            await Step(client, async () =>
            {
                var table = new int[M001.Addr.DpiPositions];
                for (int i = 0; i < table.Length; i++)
                {
                    var block = await client.ReadAreaAsync(M001.Addr.DpiTable + i * M001.Addr.DpiBlockLength, M001.Addr.DpiBlockLength);
                    table[i] = M001.DecodeSetting(SettingId.Dpi, block) ?? 0;
                }
                State.DpiPresets = table;
            });
            await Step(client, () => ReadCombinedAsync(client, firstTry));
            await Step(client, async () => State.MouseChipId = await client.ReadChipIdAsync(receiver: false));
            await Step(client, async () => State.ReceiverChipId = await client.ReadChipIdAsync(receiver: true));
            State.Hydrated = true;
            Changed();

            var caps = State.Caps;
            if (caps.ButtonMapping)
            {
                await Step(client, async () => State.Buttons = await client.ReadKeysAsync(defaults: false));
                await Step(client, async () => State.DefaultButtons = await client.ReadKeysAsync(defaults: true));
            }
            if (caps.DynamicSensitivity) await Step(client, ReadCurvesAsync);
            if (caps.Macros) await Step(client, async () => State.Macros = await client.ReadMacrosAsync());
        }
        catch (MouseTimeoutException) when (_client == client)
        {
            State.MouseResponding = false;
            Log.Info("mouse stopped answering while reading settings");
        }
        finally
        {
            _hydrating = false;
            if (_client == client)
            {
                State.Busy = false;
                Changed();
            }
        }

        async Task ReadCurvesAsync()
        {
            for (int mode = 0; mode < 4; mode++)
            {
                try
                {
                    State.Curves[mode] = await client.ReadCurveAsync(mode);
                }
                catch (MouseRejectedException)
                {
                    State.CurvesUnsupported = true;
                    return;
                }
                await Task.Delay(50);
            }
        }
    }

    async Task ReadCombinedAsync(MouseClient client, bool connecting)
    {
        var values = M001.ParseCombined(await client.ReadAreaAsync(M001.Addr.ReportUser, M001.Addr.CombinedLength));
        foreach (var (id, value) in values) Confirm(id, value);
        if (values.TryGetValue(SettingId.Ripple, out int ripple) && ripple != 0) SetSetting(SettingId.Ripple, 0);
        if (connecting && values.TryGetValue(SettingId.DynSpeedReporting, out int speed) && speed != 0) SetSetting(SettingId.DynSpeedReporting, 0);
    }

    async Task ResyncAsync(MouseClient client)
    {
        if (_hydrating || _pendingWrites.Count > 0) return;
        _hydrating = true;
        bool full = false;
        try
        {
            await Task.Delay(500);
            if (_client != client) return;
            var versions = await client.ReadVersionsAsync(1);
            if (versions is not null && versions != State.Versions)
            {
                Log.Info($"mouse firmware changed to {versions.Mouse}/{versions.Receiver}/{versions.ReceiverNxp}");
                State.Hydrated = false;
                full = true;
                return;
            }
            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.ReportEsb, 1);
                if (d.Length > 0 && d[0] <= M001.MaxRank) State.PollRank = d[0];
            });
            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.DpiRank, 1);
                if (d.Length > 0 && d[0] <= M001.MaxRank) State.DpiRank = d[0];
            });
            await Step(client, async () =>
            {
                var d = await client.ReadAreaAsync(M001.Addr.Dpi8Block, 9);
                if (M001.DecodeSetting(SettingId.Dpi, d) is int dpi) Confirm(SettingId.Dpi, dpi);
            });
            await Step(client, () => ReadCombinedAsync(client, connecting: false));
            if (State.Caps.ButtonMapping) await Step(client, async () => State.Buttons = await client.ReadKeysAsync(defaults: false));
            Log.Info("settings re-read after the mouse came back");
        }
        catch (Exception ex) when (ex is MouseTimeoutException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("resync failed", ex);
        }
        finally
        {
            _hydrating = false;
            if (full && _client == client) _ = HydrateAsync(client, force: true);
        }
    }

    async Task Step(MouseClient client, Func<Task> read)
    {
        if (_client != client) return;
        try
        {
            await read();
            Changed();
        }
        catch (MouseTimeoutException) when (_client == client)
        {
            throw;
        }
        catch (Exception ex) when (_client == client)
        {
            Log.Error("read failed", ex);
        }
        catch
        {
        }
        await Task.Delay(50);
    }

    void Confirm(SettingId id, int value)
    {
        _confirmed[id] = value;
        if (!_pendingWrites.ContainsKey(id)) State.Set(id, value);
    }

    bool _verifyingRanks, _ranksDirty;

    async Task VerifyRanksAsync(MouseClient client)
    {
        if (_verifyingRanks)
        {
            _ranksDirty = true;
            return;
        }
        _verifyingRanks = true;
        try
        {
            do
            {
                _ranksDirty = false;
                var poll = await client.ReadAreaAsync(M001.Addr.ReportEsb, 1);
                var dpi = await client.ReadAreaAsync(M001.Addr.DpiRank, 1);
                if (_client != client) return;
                OnRanks(client,
                    dpi.Length > 0 && dpi[0] <= M001.MaxRank ? dpi[0] : null,
                    poll.Length > 0 && poll[0] <= M001.MaxRank ? poll[0] : null);
            }
            while (_ranksDirty);
        }
        catch (Exception ex) when (ex is MouseTimeoutException or MouseRejectedException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("dial read failed", ex);
        }
        finally
        {
            _verifyingRanks = false;
        }
    }

    void OnRanks(MouseClient client, int? dpiRank, int? pollRank)
    {
        if (_client != client) return;
        bool dpiChanged = dpiRank is int d && State.DpiRank != d;
        bool pollChanged = pollRank is int p && State.PollRank != p;
        if (dpiRank is int dr) State.DpiRank = dr;
        if (pollRank is int pr) State.PollRank = pr;
        if (!dpiChanged && !pollChanged) return;
        Log.Info($"dial moved: dpi position {State.DpiRank}, hz position {State.PollRank}");
        Changed();
        HardwareChanged?.Invoke(new HardwareChange(dpiChanged ? State.DpiRank : null, pollChanged ? State.PollRank : null));
    }

    static string Describe(SettingId id) => id switch
    {
        SettingId.Dpi => "DPI",
        SettingId.PollRate => "POLLING RATE",
        SettingId.MotionSync => "MOTION SYNC",
        SettingId.GameMode => "SCANNING MODE",
        SettingId.SleepEnabled => "AUTO SLEEP",
        SettingId.SleepMinutes => "SLEEP TIMER",
        SettingId.Lod => "LIFT-OFF DISTANCE",
        SettingId.SensorAngle => "SENSOR ROTATION",
        SettingId.Ripple => "RIPPLE CONTROL",
        SettingId.DynEnabled => "DPI ACCELERATION",
        SettingId.DynMode => "ACCELERATION CURVE",
        SettingId.DynSpeedReporting => "SPEED READOUT",
        _ => id.ToString().ToUpperInvariant(),
    };

    public void SetSetting(SettingId id, int value)
    {
        if (_client is null) return;
        State.Set(id, value);
        Changed();
        if (_pendingWrites.Remove(id, out var previous)) previous.Cancel();
        var cancel = new CancellationTokenSource();
        _pendingWrites[id] = cancel;
        _ = WriteSettingAsync(id, value, cancel);
    }

    async Task WriteSettingAsync(SettingId id, int value, CancellationTokenSource cancel)
    {
        try
        {
            bool numeric = id is SettingId.Dpi or SettingId.PollRate or SettingId.SensorAngle or SettingId.SleepMinutes;
            await Task.Delay(numeric ? 350 : 60, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_client is not { } client) return;

        Report($"WRITING {Describe(id)}…");
        try
        {
            bool confirmed = await client.WriteSettingAsync(id, value);
            if (!confirmed)
            {
                var (address, length) = M001.SettingLocation(id);
                var actual = M001.DecodeSetting(id, await client.ReadAreaAsync(address, length));
                if (actual != value) throw new InvalidOperationException("the mouse did not keep the new value");
            }
            _confirmed[id] = value;
            if (!cancel.IsCancellationRequested) Report($"{Describe(id)} SAVED");
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            if (cancel.IsCancellationRequested || _client != client) return;
            if (_confirmed.TryGetValue(id, out int old)) State.Set(id, old);
            Report($"{Describe(id)} FAILED — {ex.Message}", error: true);
            MarkAsleepOn(ex);
            Changed();
        }
        finally
        {
            if (_pendingWrites.TryGetValue(id, out var current) && current == cancel) _pendingWrites.Remove(id);
        }
    }

    async Task<bool> RunWriteAsync(string what, Func<MouseClient, Task> write)
    {
        if (_client is not { } client) return false;
        Report($"WRITING {what}…");
        try
        {
            await write(client);
            Report($"{what} SAVED");
            Changed();
            return true;
        }
        catch (Exception ex)
        {
            if (_client != client) return false;
            Report($"{what} FAILED — {ex.Message}", error: true);
            MarkAsleepOn(ex);
            Changed();
            return false;
        }
    }

    void MarkAsleepOn(Exception ex)
    {
        if (ex is not MouseTimeoutException) return;
        State.MouseResponding = false;
        State.Hydrated = false;
    }

    public Task<bool> WriteButtonAsync(int slot, KeyTriplet binding) => RunWriteAsync(Bindings.SlotNames[slot].ToUpperInvariant(), async c =>
    {
        await c.WriteButtonAsync(slot, binding);
        var buttons = State.Buttons?.ToArray() ?? new KeyTriplet[M001.KeySlots];
        if (slot < buttons.Length) buttons[slot] = binding;
        State.Buttons = buttons;
    });

    public Task<bool> WriteMacroAsync(int slot, IReadOnlyList<MacroStep> steps) => RunWriteAsync($"MACRO {slot + 1}", async c =>
    {
        await c.WriteMacroAsync(slot, steps);
        var macros = State.Macros?.ToArray() ?? new List<MacroStep>?[Macros.Slots];
        macros[slot] = steps.Count > 0 ? steps.ToList() : null;
        State.Macros = macros;
    });

    public Task<bool> WriteCustomCurveAsync(Curve curve) => RunWriteAsync("CUSTOM CURVE", async c =>
    {
        await c.WriteCustomCurveAsync(curve);
        State.Curves[Curves.CustomMode] = curve;
    });

    public void Dispose()
    {
        _scanTimer.Dispose();
        var client = _client;
        _client = null;
        client?.Dispose();
    }
}
