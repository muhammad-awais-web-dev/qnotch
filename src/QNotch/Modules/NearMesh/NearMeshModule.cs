using System.Windows.Threading;
using QNotch.Core;

namespace QNotch.Modules.NearMesh;

/// <summary>What the NearMesh views show. UI thread only.</summary>
internal sealed class NearMeshState
{
    public NearMeshAvailability Availability { get; private set; } = NearMeshAvailability.Loading;
    public IReadOnlyList<NearMeshDevice> Devices { get; private set; } = [];
    public string Error { get; private set; } = "";
    public event Action? Changed;

    public bool Busy { get; private set; }
    public string? BusyDevice { get; private set; }
    public string Line { get; private set; } = "";
    public string LineBrush { get; private set; } = "TextSecondaryBrush";
    public double Progress { get; private set; } = -1;
    public event Action? TransferChanged;

    public void Set(NearMeshAvailability availability, IReadOnlyList<NearMeshDevice>? devices, string error)
    {
        devices ??= availability == NearMeshAvailability.Ready ? Devices : [];
        if (Availability == availability && Error == error && Devices.SequenceEqual(devices)) return;
        (Availability, Devices, Error) = (availability, devices, error);
        Changed?.Invoke();
    }

    public void SetTransfer(bool busy, string? device, string line, string brush, double progress)
    {
        if (Busy == busy && BusyDevice == device && Line == line && LineBrush == brush && Progress.Equals(progress)) return;
        (Busy, BusyDevice, Line, LineBrush, Progress) = (busy, device, line, brush, progress);
        TransferChanged?.Invoke();
    }
}

/// <summary>
/// NearMesh: send files and folders to nearby NearMesh devices through the opt-in
/// NearMesh local API. It mirrors Taildrop, but NearMesh owns discovery, pairing,
/// consent, queueing and transfer; QNotch only reads devices and starts or cancels
/// transfers while its panel is open or a transfer it started is active.
/// </summary>
public sealed class NearMeshModule : INotchModule, ICadenceAware
{
    internal const string TabId = "nearmesh", Icon = "\uE968";
    static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(10);
    static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    readonly NearMeshState _st = new();
    ModuleContext _ctx = null!;
    NearMeshClient? _client;
    DispatcherTimer? _timer;
    Cadence _cadence = Cadence.Slow;
    bool _refreshing, _again, _polling;
    HashSet<string> _activeTransfers = [];
    string _activeDeviceName = "";
    bool _queuedOffline;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        ctx.Tabs.Register(new TabDescriptor(TabId, "NearMesh", Icon, 46, () => new NearMeshTab(this, _st, ctx.Shell)));
        ctx.Cards.Register(new CardDescriptor(TabId, "NearMesh", 86, () => new NearMeshCard(this, _st, ctx.Shell)));
        ctx.Drops.Register(new DropSourceDescriptor(TabId, "NearMesh", Icon, 21, files =>
            DropTargets(_st, (d, paths) =>
            {
                Send(d, paths);
                ctx.Shell.SelectTab(TabId);
            })));
        if (ctx.Settings.ReadOnly) { Seed(); return; }
        _client = new NearMeshClient();
        ctx.Shell.FileDragEntered += Refresh;
        ctx.Shell.TabChanged += _ => { UpdateTimer(); if (_cadence == Cadence.Fast && Watching) Refresh(); };
    }

    public void SetCadence(Cadence cadence)
    {
        _cadence = cadence;
        if (cadence == Cadence.Fast) Refresh();
        UpdateTimer();
    }

    bool Watching => _ctx.Shell.ActiveTab is TabId or "home";

    void UpdateTimer()
    {
        if (_client is null) return;
        var on = (_cadence == Cadence.Fast && Watching) || _activeTransfers.Count > 0;
        if (on && _timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, _ctx.Dispatcher) { Interval = PollEvery };
            _timer.Tick += (_, _) =>
            {
                if (_activeTransfers.Count > 0) PollTransfers();
                else if (_cadence == Cadence.Fast && Watching && DateTime.UtcNow.Second % (int)RefreshEvery.TotalSeconds == 0) Refresh();
            };
        }
        if (on) _timer!.Start(); else _timer?.Stop();
    }

    internal void Refresh()
    {
        if (_client is not { } client) return;
        if (_refreshing) { _again = true; return; }
        _refreshing = true;
        Task.Run(async () =>
        {
            NearMeshAvailability availability;
            IReadOnlyList<NearMeshDevice>? devices = null;
            var error = "";
            try
            {
                devices = await client.GetDevicesAsync(default).ConfigureAwait(false);
                availability = NearMeshAvailability.Ready;
            }
            catch (NearMeshException ex) when (ex.Availability is { } state)
            {
                availability = state;
                error = ex.Message;
            }
            catch (Exception ex)
            {
                Log.Warn("NearMesh: refresh failed", ex);
                availability = NearMeshAvailability.Ready;
                error = ex is NearMeshException ? ex.Message : "NearMesh could not be read.";
            }
            _ctx.Bus.Run(() =>
            {
                _st.Set(availability, devices, error);
                _refreshing = false;
                if (_again) { _again = false; Refresh(); }
            });
        });
    }

    internal void Send(NearMeshDevice device, IReadOnlyList<string> paths)
    {
        if (_st.Busy || device.Blocked) return;
        var items = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (items.Count == 0)
        {
            _st.SetTransfer(false, null, "Nothing to send.", "DangerBrush", -1);
            return;
        }
        if (_client is not { } client)
        {
            _st.SetTransfer(false, null, $"Sent {Count(items.Count, "item")} to {device.Name}", "SuccessBrush", -1);
            return;
        }
        _activeDeviceName = device.Name;
        _queuedOffline = !device.Online;
        _st.SetTransfer(true, device.Id,
            device.Online ? $"Sending {Count(items.Count, "item")} to {device.Name}"
                          : $"Queueing {Count(items.Count, "item")} for {device.Name}",
            "TextSecondaryBrush", 0);
        Task.Run(async () =>
        {
            try
            {
                var result = await client.SendAsync(device.Id, items, default).ConfigureAwait(false);
                _ctx.Bus.Run(() =>
                {
                    _activeTransfers = result.Transfers.Where(t => !t.IsTerminal).Select(t => t.Id).ToHashSet();
                    _queuedOffline = result.QueuedOffline;
                    ApplyTransfers(result.Transfers);
                    UpdateTimer();
                    if (_activeTransfers.Count > 0) PollTransfers();
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"NearMesh: send to {device.Name} failed", ex);
                _ctx.Bus.Run(() =>
                {
                    _activeTransfers.Clear();
                    var failure = ex is NearMeshException ? ex.Message : "NearMesh could not start the transfer.";
                    _st.SetTransfer(false, null, failure, "DangerBrush", -1);
                    _ctx.Shell.Peek(Icon, $"NearMesh: {failure}", "DangerBrush");
                    Refresh();
                });
            }
        });
    }

    void PollTransfers()
    {
        if (_client is not { } client || _polling || _activeTransfers.Count == 0) return;
        _polling = true;
        var wanted = _activeTransfers.ToHashSet();
        Task.Run(async () =>
        {
            try
            {
                var all = await client.GetTransfersAsync(default).ConfigureAwait(false);
                var mine = all.Where(t => wanted.Contains(t.Id)).ToList();
                _ctx.Bus.Run(() =>
                {
                    // A transfer NearMesh no longer reports has left its active list; treat the
                    // remaining reported ones as authoritative rather than polling forever.
                    _activeTransfers = mine.Where(t => !t.IsTerminal).Select(t => t.Id).ToHashSet();
                    ApplyTransfers(mine);
                    UpdateTimer();
                });
            }
            catch (Exception ex)
            {
                Log.Warn("NearMesh: transfer poll failed", ex);
                _ctx.Bus.Run(() =>
                {
                    if (ex is NearMeshException { Availability: { } state })
                    {
                        _activeTransfers.Clear();
                        _st.Set(state, null, ex.Message);
                        _st.SetTransfer(false, null, ex.Message, "DangerBrush", -1);
                        UpdateTimer();
                    }
                });
            }
            finally { _ctx.Bus.Run(() => _polling = false); }
        });
    }

    void ApplyTransfers(IReadOnlyList<NearMeshTransfer> transfers)
    {
        if (transfers.Count == 0)
        {
            _st.SetTransfer(false, null, $"Sent to {_activeDeviceName}", "SuccessBrush", -1);
            return;
        }
        var total = transfers.Sum(t => Math.Max(0, t.FileSizeBytes));
        var done = transfers.Sum(t => Math.Clamp(t.BytesTransferred, 0, Math.Max(0, t.FileSizeBytes)));
        var progress = total > 0 ? (double)done / total : transfers.All(t => t.IsTerminal) ? 1 : 0;
        var failed = transfers.Count(t => t.IsFailure);
        var active = transfers.FirstOrDefault(t => !t.IsTerminal);
        if (active is not null)
        {
            var verb = _queuedOffline || active.Status.Equals("queued", StringComparison.OrdinalIgnoreCase)
                ? "Queued for" : "Sending to";
            var name = active.FileName.Length > 0 ? $"{active.FileName} · " : "";
            _st.SetTransfer(true, _st.BusyDevice, $"{name}{verb} {_activeDeviceName}", "TextSecondaryBrush", progress);
            return;
        }
        var line = failed == transfers.Count
            ? $"Could not send to {_activeDeviceName}"
            : failed > 0
                ? $"Sent {Count(transfers.Count - failed, "item")} to {_activeDeviceName}, {Count(failed, "item")} failed"
                : _queuedOffline ? $"Queued for {_activeDeviceName}" : $"Sent {Count(transfers.Count, "item")} to {_activeDeviceName}";
        _st.SetTransfer(false, null, line, failed == transfers.Count ? "DangerBrush" : "SuccessBrush", -1);
        _ctx.Shell.Peek(Icon, line, failed == transfers.Count ? "DangerBrush" : "SuccessBrush");
    }

    internal void Cancel()
    {
        if (_client is not { } client || _activeTransfers.Count == 0) return;
        var ids = _activeTransfers.ToList();
        _st.SetTransfer(true, _st.BusyDevice, "Cancelling...", "TextSecondaryBrush", _st.Progress);
        Task.Run(async () =>
        {
            foreach (var id in ids)
            {
                try { await client.CancelAsync(id, default).ConfigureAwait(false); }
                catch (Exception ex) { Log.Warn("NearMesh: cancel failed", ex); }
            }
            _ctx.Bus.Run(PollTransfers);
        });
    }

    internal static IReadOnlyList<DropTarget> DropTargets(
        NearMeshState st, Action<NearMeshDevice, string[]> send)
    {
        if (NearMeshEmpty.For(st) is { } empty)
            return [new DropTarget("unavailable", empty.Title, Icon, _ => { }, Enabled: false)];
        if (st.Availability != NearMeshAvailability.Ready)
            return [new DropTarget("unavailable", "Checking NearMesh", Icon, _ => { }, "One moment", Enabled: false)];
        return st.Devices.Select(d =>
        {
            var reason = d.Blocked ? "Blocked" : st.Busy ? "Busy sending" : null;
            var subtitle = reason ?? StatusText(d);
            return new DropTarget(d.Id, d.Name, NearMeshUi.DeviceGlyph(d), paths => send(d, paths), subtitle, Enabled: reason is null);
        }).ToList();
    }

    internal static string StatusText(NearMeshDevice d)
    {
        if (d.Blocked) return "Blocked";
        var platform = NearMeshUi.PlatformName(d.Platform);
        var presence = d.Online ? "Online" : d.Presence.Length > 0 ? Capitalize(d.Presence) : "Offline, will queue";
        if (!d.Online && !presence.Contains("queue", StringComparison.OrdinalIgnoreCase)) presence += ", will queue";
        return platform.Length > 0 ? $"{platform} · {presence}" : presence;
    }

    static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    internal static string Count(int n, string noun = "file") => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    void Seed()
    {
        _st.Set(NearMeshAvailability.Ready,
        [
            new("demo-phone", "Awais phone", "android", true, "online", true, false),
            new("demo-laptop", "work-laptop", "windows", true, "online", true, false),
            new("demo-tablet", "tablet", "android", false, "offline", false, false),
        ], "");
    }
}
