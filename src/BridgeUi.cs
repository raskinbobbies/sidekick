using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Net.Codecrete.QrCodeGenerator;
using Sidekick.Bridge;

namespace Sidekick;

public partial class MainWindow : IBridgeHost
{
    private readonly BridgeHandles bridgeHandles = new();
    private readonly DispatcherTimer pairingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private BridgeAuth? bridgeAuth;
    private CloudRealtimeService? cloudRealtime;
    private BridgeServer? bridgeServer;
    private BridgeMdns? bridgeMdns;
    private X509Certificate2? bridgeCert;
    private PairingSession? activePairing;

    private void InitializeBridge(bool check)
    {
        if (check) return;
        bridgeAuth = new BridgeAuth();
        cloudRealtime = new CloudRealtimeService();
        pairingTimer.Tick += (_, _) => UpdatePairingCountdown();
        RefreshBridgeUi();
    }

    private void CloseBridge()
    {
        pairingTimer.Stop();
        bridgeMdns?.Dispose();
        bridgeMdns = null;
        if (bridgeServer != null)
        {
            _ = bridgeServer.DisposeAsync();
            bridgeServer = null;
        }
        bridgeCert?.Dispose();
        bridgeCert = null;
        cloudRealtime?.Dispose();
        cloudRealtime = null;
    }

    private void CloudSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (cloudRealtime == null || updating) return;
        cloudRealtime.UpdateSettings(cloudRealtime.Settings with
        {
            Enabled = CloudRealtimeEnabled.IsChecked == true,
            AllowThreadContentEgress = CloudEgressConsent.IsChecked == true,
            Model = CloudModelBox.Text
        });
        RefreshCloudUi();
    }

    private void CloudModelLostFocus(object sender, RoutedEventArgs e)
    {
        if (cloudRealtime == null || updating) return;
        cloudRealtime.UpdateSettings(cloudRealtime.Settings with { Model = CloudModelBox.Text });
        RefreshCloudUi();
    }

    private void SaveApiKeyClick(object sender, RoutedEventArgs e)
    {
        if (cloudRealtime == null) return;
        var key = OpenAiKeyBox.Password.Trim();
        if (string.IsNullOrEmpty(key))
        {
            CloudStatusText.Text = "Paste your OpenAI API key first.";
            return;
        }
        try
        {
            cloudRealtime.SaveApiKey(key);
            OpenAiKeyBox.Clear();
            cloudRealtime.UpdateSettings(cloudRealtime.Settings with { Enabled = true, Model = CloudModelBox.Text });
            RefreshCloudUi();
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = $"Could not save key: {ex.Message}";
        }
    }

    private void ClearApiKeyClick(object sender, RoutedEventArgs e)
    {
        if (cloudRealtime == null) return;
        cloudRealtime.ClearApiKey();
        OpenAiKeyBox.Clear();
        cloudRealtime.UpdateSettings(cloudRealtime.Settings with { Enabled = false });
        RefreshCloudUi();
    }

    private void RefreshCloudUi()
    {
        if (closed || designer || cloudRealtime == null) return;
        var s = cloudRealtime.Settings;
        updating = true;
        CloudRealtimeEnabled.IsChecked = s.Enabled;
        CloudEgressConsent.IsChecked = s.AllowThreadContentEgress;
        if (!CloudModelBox.IsKeyboardFocused) CloudModelBox.Text = s.Model;
        updating = false;
        ClearApiKeyButton.IsEnabled = cloudRealtime.HasApiKey;
        CloudStatusText.Text = !cloudRealtime.HasApiKey
            ? "No API key saved. Use a spend-capped project key (encrypted with DPAPI CurrentUser)."
            : s.Enabled
                ? $"Ready ({s.Model}) · Thread contents {(s.AllowThreadContentEgress ? "allowed" : "blocked")} · DPAPI protected"
                : "API key saved (disabled). Toggle Cloud Voice on to mint 60s iPhone tokens.";
    }

    private void FirewallSetupClick(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath ?? "";
        if (string.IsNullOrEmpty(exe))
        {
            BridgeStatusText.Text = "Could not locate Sidekick.exe path.";
            return;
        }
        bool ok = BridgeFirewall.InstallPrivateFirewallRule(exe, BridgeFirewall.DefaultPort);
        BridgeStatusText.Text = ok
            ? $"Firewall rule added for TCP {BridgeFirewall.DefaultPort} (Private / LocalSubnet)."
            : "Firewall setup cancelled or failed.";
        RefreshBridgeUi();
    }

    private async void BridgeToggleClick(object sender, RoutedEventArgs e)
    {
        if (bridgeServer != null)
        {
            pairingTimer.Stop();
            activePairing = null;
            bridgeAuth?.CancelPairingSession();
            bridgeMdns?.Dispose();
            bridgeMdns = null;
            await bridgeServer.DisposeAsync();
            bridgeServer = null;
            PairingQrImage.Source = null;
            CopyPairUriButton.Visibility = Visibility.Collapsed;
            RefreshBridgeUi();
            return;
        }

        var diag = BridgeFirewall.Inspect(BridgeFirewall.DefaultPort);
        if (diag.State == FirewallDiagnosticState.PortUnavailable)
        {
            BridgeStatusText.Text = diag.Summary;
            return;
        }

        try
        {
            bridgeAuth ??= new BridgeAuth();
            var lanIp = BridgeFirewall.FindPrimaryLanIPv4();
            bridgeCert?.Dispose();
            bridgeCert = BridgeCertificate.LoadOrCreate(lanAddress: lanIp);
            bridgeServer = new BridgeServer(bridgeAuth, this, bridgeCert, port: BridgeFirewall.DefaultPort);
            bridgeServer.Start();
            bridgeMdns = new BridgeMdns();
            bridgeMdns.Start(bridgeAuth.BridgeId, bridgeServer.BoundPort);
            RefreshBridgeUi();
        }
        catch (Exception ex)
        {
            BridgeStatusText.Text = $"Could not start bridge: {ex.Message}";
        }
    }

    private void PairClick(object sender, RoutedEventArgs e)
    {
        if (bridgeServer == null || bridgeAuth == null) return;
        var host = BridgeFirewall.FindPrimaryLanIPv4()?.ToString() ?? "127.0.0.1";
        activePairing = bridgeAuth.CreatePairingSession(host, bridgeServer.BoundPort, bridgeServer.CertLeafDerSha256Hex);
        PairingQrImage.Source = RenderQrImage(activePairing.PairingUri);
        CopyPairUriButton.Visibility = Visibility.Visible;
        pairingTimer.Start();
        UpdatePairingCountdown();
    }

    private void CopyPairUriClick(object sender, RoutedEventArgs e)
    {
        if (activePairing == null) return;
        try { Clipboard.SetText(activePairing.PairingUri); } catch { }
    }

    private void UpdatePairingCountdown()
    {
        if (activePairing == null)
        {
            pairingTimer.Stop();
            return;
        }
        var remaining = (int)Math.Ceiling((activePairing.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds);
        if (remaining <= 0)
        {
            activePairing = null;
            bridgeAuth?.CancelPairingSession();
            pairingTimer.Stop();
            PairingQrImage.Source = null;
            CopyPairUriButton.Visibility = Visibility.Collapsed;
            PairingTitle.Text = "Pairing code expired";
            PairingHint.Text = "Click Pair iPhone to generate a fresh 90-second QR code.";
            RefreshBridgeUi();
            return;
        }
        PairingTitle.Text = $"Scan in Sidekick iPhone ({remaining}s)";
        PairingHint.Text = "Single-use LAN pairing code with leaf-DER certificate pinning.";
    }

    private void RefreshBridgeUi()
    {
        if (closed || designer) return;
        bool running = bridgeServer?.IsRunning == true;
        BridgeToggleButton.Content = running ? "Stop phone bridge" : "Start phone bridge";
        PairButton.IsEnabled = running;
        RefreshCloudUi();

        if (running)
        {
            var lan = BridgeFirewall.FindPrimaryLanIPv4()?.ToString() ?? "localhost";
            BridgeStatusText.Text = $"Listening on {lan}:{bridgeServer!.BoundPort} (TLS pinned, unelevated)";
        }
        else
        {
            BridgeStatusText.Text = "Checking firewall and LAN status…";
            _ = Task.Run(() => BridgeFirewall.Inspect(BridgeFirewall.DefaultPort)).ContinueWith(t =>
            {
                if (closed || t.IsFaulted || bridgeServer?.IsRunning == true) return;
                var diag = t.Result;
                Dispatcher.InvokeAsync(() =>
                {
                    if (closed || bridgeServer?.IsRunning == true) return;
                    BridgeStatusText.Text = diag.State == FirewallDiagnosticState.Ready
                        ? $"Stopped · {diag.Summary}"
                        : diag.Summary;
                });
            });
        }

        PairedDevicesPanel.Children.Clear();
        var paired = bridgeAuth?.ListDevices() ?? [];
        if (paired.Length == 0)
        {
            PairedDevicesPanel.Children.Add(new TextBlock
            {
                Text = "No paired iPhones yet.",
                Foreground = Art.Muted,
                FontSize = 12,
                Margin = new Thickness(2, 4, 0, 0)
            });
            return;
        }

        foreach (var dev in paired)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var revoke = new Button
            {
                Content = "Revoke",
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4),
                Background = Art.Color("#3D2225"),
                Foreground = Art.Color("#FFB4BA")
            };
            var id = dev.DeviceId;
            revoke.Click += async (_, _) =>
            {
                if (bridgeServer != null) await bridgeServer.RevokeDeviceAsync(id);
                else bridgeAuth?.RevokeDevice(id);
                RefreshBridgeUi();
            };
            DockPanel.SetDock(revoke, Dock.Right);
            row.Children.Add(revoke);
            row.Children.Add(new TextBlock
            {
                Text = $"{dev.DeviceName}   ·   last seen {dev.LastSeenAt.LocalDateTime:HH:mm}",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13
            });
            PairedDevicesPanel.Children.Add(row);
        }
    }

    internal static ImageSource RenderQrImage(string text)
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        int size = qr.Size;
        var group = new GeometryGroup();
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (qr.GetModule(x, y))
                    group.Children.Add(new RectangleGeometry(new Rect(x, y, 1, 1)));
            }
        }
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, group));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    // --- IBridgeHost (zero references to Probe.Query or Discussion) ---

    HandleTarget[] IBridgeHost.ListThreads(string? filter, bool attentionOnly)
    {
        return Dispatcher.Invoke(() =>
        {
            var targets = bridgeHandles.SyncRows(rows, Pinned, r => sidebar.Any(s => s.Key == r.Key));
            IEnumerable<HandleTarget> q = targets;
            if (attentionOnly) q = q.Where(t => t.NeedsAttention);
            if (!string.IsNullOrWhiteSpace(filter))
            {
                var term = filter.Trim();
                q = q.Where(t =>
                    t.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    t.Project.Contains(term, StringComparison.OrdinalIgnoreCase));
            }
            return q.ToArray();
        });
    }

    HandleLookupResult IBridgeHost.ResolveHandle(string? handle) => bridgeHandles.Resolve(handle);

    async Task<BridgeReadThreadResult> IBridgeHost.ReadThreadAsync(
        HandleTarget target,
        string consumerMode,
        int maxMessages,
        int maxChars,
        CancellationToken ct)
    {
        // Explicit Cloud data-egress consent gate (off by default).
        if (string.Equals(consumerMode, "cloud_voice", StringComparison.OrdinalIgnoreCase) &&
            cloudRealtime?.Settings.AllowThreadContentEgress != true)
            return new(false, "cloud_egress_disabled");

        var remote = server;
        if (remote == null)
            return new(false, "t3_read_disconnected");

        var threadId = target.ThreadId;
        if (string.IsNullOrEmpty(threadId))
        {
            // Trigger one on-demand catalog refresh if the thread was created after connect.
            await Dispatcher.InvokeAsync(() => RefreshCatalogAsync()).Task.Unwrap().ConfigureAwait(false);
            var refreshed = Dispatcher.Invoke(() => rows.FirstOrDefault(r => r.Key == target.SidebarKey));
            threadId = refreshed?.Id;
            if (string.IsNullOrEmpty(threadId))
                return new(false, "thread_id_unavailable");
        }

        try
        {
            var detail = await remote.ReadThreadAsync(threadId, maxMessages, maxChars, ct).ConfigureAwait(false);
            return new(true, Detail: detail);
        }
        catch (Exception ex) when (T3Monitor.IsAuthRevokedException(ex))
        {
            await Dispatcher.InvokeAsync(() => Disconnect("Read authorization revoked. Reconnect in Threads.")).Task.ConfigureAwait(false);
            return new(false, "t3_read_disconnected");
        }
        catch (OperationCanceledException)
        {
            return new(false, "read_timeout");
        }
        catch
        {
            return new(false, "read_failed");
        }
    }

    async Task<SwitchResult> IBridgeHost.SwitchThreadAsync(HandleTarget target, CancellationToken ct)
    {
        return await coordinator.SwitchAsync(
            SwitchCaller.Bridge,
            0,
            target.SidebarKey,
            null,
            after => Dispatcher.InvokeAsync(() =>
            {
                if (closed) return;
                sidebar = after;
                stale = false;
                revision++;
                policy.Manual(Now);
                Merge();
                if (Selected is { } current)
                {
                    int index = Array.IndexOf(sidebar, current);
                    Announce(current.Title, $"{index + 1} of {sidebar.Length}  ·  {current.Project}", 2400);
                }
                RenderRows();
                PaintCaption();
            }).Task,
            ct).ConfigureAwait(false);
    }

    void IBridgeHost.SetQuietMode(int minutes)
    {
        int clamped = Math.Clamp(minutes, 0, 60);
        Dispatcher.InvokeAsync(() =>
        {
            quietUntil = clamped == 0 ? 0 : Now + clamped * 60_000L;
            threadMessage = clamped == 0 ? "Quiet mode ended." : $"Quiet mode active for {clamped} min.";
            PaintCaption();
        });
    }

    Task<RealtimeSessionMintResult> IBridgeHost.MintCloudRealtimeSessionAsync(string deviceId, CancellationToken ct)
    {
        if (cloudRealtime == null)
            return Task.FromResult(new RealtimeSessionMintResult(false, 403, Error: "cloud_disabled"));
        return cloudRealtime.MintSessionAsync(deviceId, ct: ct);
    }

    void IBridgeHost.OnDeviceDisconnected(string deviceId) => cloudRealtime?.ReleaseLease(deviceId);
}
