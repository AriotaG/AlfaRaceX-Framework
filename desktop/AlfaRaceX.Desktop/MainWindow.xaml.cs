using AlfaRaceX.Updater;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace AlfaRaceX.Desktop;

public partial class MainWindow : Window
{
    private const string UiHost = "app.alfaracex.local";
    private const string DisclaimerVersion = "2026-09-24-v1";
    private readonly HistoryRepository _history = new(DesktopPaths.Database);
    private readonly UpdateCoordinator _updates = new();
    private readonly BackupRestoreService _backups = new();
    private readonly Dictionary<string, PreparedFirmware> _prepared = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _operation;
    private UpdateManifest? _manifest;
    private int _manifestGeneration;
    internal Func<string, IPedalRaceXTransport> PedalTransportFactory { get; set; } = port => new PedalRaceXSerialTransport(port);

    public MainWindow()
    {
        InitializeComponent();
        // WPF work-area coordinates exclude the taskbar and follow system scaling.
        // Start on the primary work area, including displays smaller than the design size.
        Rect workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        InitializeDeviceNotifications();
        DesktopPaths.Ensure();
        StartupLog.Write("INITIALIZE_DATABASE");
        _history.Initialize();
        StartupLog.Write("DATABASE_READY");
        int interrupted = _history.RecoverInterruptedOperations();
        StartupLog.Write($"RECOVERY_CHECK_COMPLETE interruptedOperations={interrupted}");
        if (interrupted > 0)
            _history.AddEvent("ERROR", "RECOVERY", $"Rilevate {interrupted} operazioni interrotte. Verificare log, backup e dispositivo; nessuna ripresa automatica.");
        _history.AddEvent("INFO", "APP", $"Avvio AlfaRaceX Desktop {AppVersion}.");
        Loaded += OnLoaded;
        Closing += (_, e) =>
        {
            if (_operation is null) return;
            e.Cancel = true;
            _operation.Cancel();
            Post("error", new { message = "Annullamento richiesto. Attendi l'arresto dell'operazione prima di chiudere." });
        };
    }

    private static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            StartupLog.Write("CREATE_WEBVIEW2");
            // Diagnostic switch for the 0xC0000022 GPU-process failure seen on one PC
            // (FUNCTIONAL_VALIDATION_2026-09-26): isolates GPU from profile/permission causes.
            bool disableGpu = Environment.GetCommandLineArgs()
                .Contains("--webview-disable-gpu", StringComparer.OrdinalIgnoreCase);
            var options = new CoreWebView2EnvironmentOptions(disableGpu ? "--disable-gpu" : null);
            StartupLog.Write(disableGpu ? "WEBVIEW2_GPU_DISABLED" : "WEBVIEW2_GPU_DEFAULT");
            var environment = await CoreWebView2Environment.CreateAsync(null, DesktopPaths.WebView2, options);
            await Browser.EnsureCoreWebView2Async(environment);
            Browser.CoreWebView2.ProcessFailed += (_, failure) =>
                _history.AddEvent("ERROR", "WEBVIEW2",
                    $"Processo {failure.ProcessFailedKind}, motivo {failure.Reason}, exit {failure.ExitCode}: {failure.ProcessDescription}");

            string webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!Directory.Exists(webRoot))
                throw new DirectoryNotFoundException($"UI locale non trovata: {webRoot}");

            Browser.CoreWebView2.SetVirtualHostNameToFolderMapping(
                UiHost,
                webRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);

            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.CoreWebView2.Settings.IsWebMessageEnabled = true;

            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri? uri) ||
                    uri.Scheme != "https" || !uri.IsDefaultPort ||
                    !string.Equals(uri.Host, UiHost, StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
            };
            Browser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
            Browser.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            Browser.Source = new Uri($"https://{UiHost}/index.html");
            StartupLog.Write("WEBVIEW2_READY");
        }
        catch (Exception ex)
        {
            StartupLog.Write("WEBVIEW2_FAILED", ex);
            _history.AddEvent("ERROR", "UI", ex.Message);
            MessageBox.Show(
                "Impossibile avviare l'interfaccia AlfaRaceX.\n\n" + ex.Message,
                "AlfaRaceX",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) ||
                source.Scheme != "https" || source.Host != UiHost || !source.IsDefaultPort)
                throw new InvalidOperationException("Origine messaggio UI non autorizzata.");
            using JsonDocument doc = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = doc.RootElement;
            string action = root.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? "" : "";
            JsonElement payload = root.TryGetProperty("payload", out JsonElement p) ? p.Clone() : default;
            await HandleActionAsync(action, payload);
        }
        catch (Exception ex)
        {
            Log("ERROR", "BRIDGE", ex.Message);
            Post("error", new { message = ex.Message });
        }
    }

    private async Task HandleActionAsync(string action, JsonElement payload)
    {
        if (!IsDisclaimerAccepted() &&
            action is not ("initialize" or "acceptDisclaimer" or "exitApplication" or "openExternal"))
            throw new InvalidOperationException("Per utilizzare AlfaRaceX è necessario accettare il disclaimer di sicurezza.");

        switch (action)
        {
            case "initialize":
                await SendInitialStateAsync();
                break;
            case "acceptDisclaimer":
                AcceptDisclaimer();
                break;
            case "exitApplication":
                Close();
                break;
            case "refreshDashboard":
                await SendDashboardAsync();
                break;
            case "obdRead":
                await ReadObdAsync(ReadString(payload, "host"), checked((int)ReadLong(payload, "port")),
                    payload.TryGetProperty("continuous", out var continuous) && continuous.GetBoolean());
                break;
            case "obdView":
                SetObdView(payload.GetProperty("visible").GetBoolean(), ReadString(payload, "group"));
                break;
            case "loadManifest":
                await SendManifestAsync(force: true);
                break;
            case "prepareUpdate":
                await PrepareUpdateAsync();
                break;
            case "flashRole":
                await FlashRoleAsync(ReadString(payload, "role"));
                break;
            case "createBackup":
                await CreateBackupAsync(ReadString(payload, "role"));
                break;
            case "listBackups":
                SendBackups();
                break;
            case "restoreBackup":
                await RestoreBackupAsync(ReadLong(payload, "id"));
                break;
            case "importBackup":
                ImportBackup(ReadString(payload, "role"));
                break;
            case "getLogs":
                SendLogs();
                break;
            case "pedalPorts":
                Post("pedalPorts", PedalRaceXSerialTransport.AvailablePorts());
                break;
            case "pedalRead":
                await PedalRaceXAsync(ReadString(payload, "port"), null, null);
                break;
            case "pedalApply":
                await PedalRaceXAsync(ReadString(payload, "port"), checked((int)ReadLong(payload, "mode")), checked((int)ReadLong(payload, "power")));
                break;
            case "clearLogs":
                _history.ClearEvents();
                Log("INFO", "LOG", "Cronologia log azzerata dall'utente.");
                SendLogs();
                break;
            case "cancelOperation":
                _operation?.Cancel();
                break;
            case "openDataFolder":
                OpenFolder(DesktopPaths.Root);
                break;
            case "openBackupFolder":
                OpenFolder(DesktopPaths.Backups);
                break;
            case "openBackupLocation":
                OpenFileLocation(ReadLong(payload, "id"));
                break;
            case "openExternal":
                OpenExternal(ReadString(payload, "url"));
                break;
            default:
                throw new InvalidOperationException($"Azione UI non supportata: {action}");
        }
    }

    private async Task SendInitialStateAsync()
    {
        Post("appInfo", new
        {
            appVersion = AppVersion,
            dataRoot = DesktopPaths.Root,
            backupRoot = DesktopPaths.Backups,
            database = DesktopPaths.Database,
            product = "AlfaRaceX",
            repository = "https://github.com/AriotaG/AlfaRaceX-Framework",
            disclaimerVersion = DisclaimerVersion,
            disclaimerAccepted = IsDisclaimerAccepted(),
            disclaimerAcceptedUtc = _history.GetSetting("DisclaimerAcceptedUtc"),
            interruptedOperations = _history.CountInterruptedOperations()
        });
        await SendDashboardAsync();
        await SendManifestAsync(force: false);
        SendBackups();
        SendLogs();
    }

    private async Task SendDashboardAsync()
    {
        if (_windowClosed) return;
        int generation = ++_dashboardGeneration;
        int? dfuCount;
        string? deviceError = null;
        try { dfuCount = await Task.Run(() => UsbDeviceEnumerator.FindDfuPaths().Count); }
        catch (Exception ex)
        {
            dfuCount = null;
            deviceError = ex.Message;
            Log("ERROR", "USB", "Enumerazione USB fallita: " + ex.Message);
        }

        if (_windowClosed || generation != _dashboardGeneration) return;
        string firmwareVersion = _manifest?.Version ?? "—";
        string channel = _manifest?.Channel ?? "Release Candidate";
        Post("dashboard", new
        {
            appVersion = AppVersion,
            firmwareVersion,
            channel,
            dfuCount,
            deviceError,
            backupCount = _history.CountBackups(),
            preparedCount = _prepared.Count,
            dataRoot = DesktopPaths.Root
        });
    }

    private async Task SendManifestAsync(bool force)
    {
        try
        {
            if (_manifest is null || force)
            {
                if (_operation is not null) return;
                int generation = ++_manifestGeneration;
                UpdateManifest candidate = await _updates.LoadManifestAsync(CancellationToken.None);
                // A newer request or a started operation owns the current firmware state.
                if (generation != _manifestGeneration || _operation is not null) return;
                _prepared.Clear();
                _manifest = candidate;
            }

            Post("manifest", new
            {
                version = _manifest.Version,
                channel = _manifest.Channel,
                targets = _manifest.Targets.Select(t => new
                {
                    id = t.Id,
                    label = t.Label,
                    portHint = t.PortHint,
                    sha256 = t.Sha256,
                    prepared = _prepared.ContainsKey(t.Id),
                    installed = _history.GetInstalledFirmware(t.Id)
                })
            });
            await SendDashboardAsync();
        }
        catch (Exception ex)
        {
            Log("WARN", "UPDATE", "Manifest firmware non disponibile: " + ex.Message);
            Post("manifestError", new { message = ex.Message });
        }
    }

    private async Task PrepareUpdateAsync()
    {
        await RunExclusiveAsync("UPDATE", async ct =>
        {
            ++_manifestGeneration;
            _prepared.Clear();
            _manifest ??= await _updates.LoadManifestAsync(ct);
            var progress = new Progress<(string Message, int Progress)>(p =>
                Post("operationProgress", new { kind = "prepare", message = p.Message, progress = p.Progress }));

            IReadOnlyList<PreparedFirmware> prepared = await _updates.PrepareAsync(_manifest, progress, ct);
            _prepared.Clear();
            foreach (PreparedFirmware firmware in prepared)
                _prepared[firmware.Target.Id] = firmware;

            Log("INFO", "UPDATE", $"Firmware {_manifest.Version} scaricati e verificati SHA-256.");
            Post("operationComplete", new { kind = "prepare", message = "Firmware scaricati e verificati." });
            await SendManifestAsync(force: false);
        });
    }

    private async Task FlashRoleAsync(string role)
    {
        role = NormalizeRole(role);
        if (!_prepared.TryGetValue(role, out PreparedFirmware? firmware))
            throw new InvalidOperationException("Prima scarica e verifica il pacchetto firmware.");

        await RunExclusiveAsync("FLASH", async ct =>
        {
            var progress = new Progress<(string Message, int Progress)>(p =>
                Post("operationProgress", new { kind = "flash", role, message = p.Message, progress = p.Progress }));

            Log("INFO", "FLASH", $"Avvio programmazione {role} firmware {_manifest?.Version}.");
            string version = _manifest?.Version ?? "?";
            FlashOutcome outcome = await _updates.FlashAsync(firmware, progress, msg => Log("INFO", "DFU", msg), ct,
                DesktopPaths.Backups, CatalogSafetyBackup, ConfirmDfuTarget, BuildRoleSignatures(), ConfirmRoleOverride, version);
            _history.SetInstalledFirmware(role, version, outcome.Boot.ToString(), DateTime.UtcNow);
            if (outcome.BootConfirmed)
            {
                Log("INFO", "FLASH", outcome.Detail);
                Post("operationComplete", new { kind = "flash", role, message = $"{role} V.{outcome.ReadVersion} installato e avviato." });
            }
            else
            {
                Log("WARN", "FLASH", outcome.Detail);
                Post("operationWarning", new { kind = "flash", role, message = outcome.Detail });
            }
            await SendManifestAsync(force: false); // refresh the installed line, keep prepared images
        });
    }

    private async Task CreateBackupAsync(string role)
    {
        role = NormalizeRole(role);
        await RunExclusiveAsync("BACKUP", async ct =>
        {
            var progress = new Progress<(string Message, int Progress)>(p =>
                Post("operationProgress", new { kind = "backup", role, message = p.Message, progress = p.Progress }));

            Log("INFO", "BACKUP", $"Avvio backup completo modulo {role}.");
            BackupResult result = await _backups.BackupAsync(
                role,
                DesktopPaths.Backups,
                progress,
                msg => Log("INFO", "DFU", msg),
                ct);

            _history.AddBackup(
                result.Role,
                result.BinPath,
                result.MetadataPath,
                result.Sha256,
                result.Size,
                DateTime.UtcNow,
                "local");

            Log("INFO", "BACKUP", $"Backup {role} catalogato: {Path.GetFileName(result.BinPath)}.");
            Post("operationComplete", new
            {
                kind = "backup", role,
                message = $"Backup {role} completato e verificato: {result.Size:N0} byte in {result.Elapsed.TotalSeconds:F1} s.\n" +
                    $"File: {result.BinPath}\nSHA-256: {result.Sha256}",
                sha256 = result.Sha256, binPath = result.BinPath, metadataPath = result.MetadataPath,
                size = result.Size, elapsedSeconds = result.Elapsed.TotalSeconds, devicePath = result.DevicePath
            });
            SendBackups();
            await SendDashboardAsync();
        });
    }

    private async Task RestoreBackupAsync(long id)
    {
        BackupRecord backup = _history.GetBackup(id)
            ?? throw new FileNotFoundException("Backup non presente nel catalogo.");
        if (!File.Exists(backup.BinPath))
            throw new FileNotFoundException("Il file del backup catalogato non esiste più.", backup.BinPath);

        await RunExclusiveAsync("RESTORE", async ct =>
        {
            var progress = new Progress<(string Message, int Progress)>(p =>
                Post("operationProgress", new { kind = "restore", role = backup.Role, message = p.Message, progress = p.Progress }));

            Log("WARN", "RESTORE", $"Avvio ripristino {backup.Role} da {Path.GetFileName(backup.BinPath)}.");
            await _backups.RestoreAsync(
                backup.Role,
                backup.BinPath,
                progress,
                msg => Log("INFO", "DFU", msg),
                ct, backup.Sha256, DesktopPaths.Backups, CatalogSafetyBackup, ConfirmDfuTarget,
                BuildRoleSignatures(), ConfirmRoleOverride);

            Log("INFO", "RESTORE", $"Ripristino {backup.Role} completato e verificato.");
            Post("operationComplete", new { kind = "restore", role = backup.Role, message = $"Ripristino {backup.Role} completato." });
        });
    }

    private bool ConfirmDfuTarget(string role, string devicePath) => Dispatcher.Invoke(() =>
        MessageBox.Show(this,
            $"Il dispositivo DFU non comunica il ruolo BH/C2/C1.\n\n" +
            $"Confermi di avere collegato fisicamente il modulo {role}?\n\n" +
            $"Dispositivo aperto:\n{devicePath}\n\n" +
            "La scrittura modifica il firmware. In caso di dubbio scegli No e verifica il collegamento.",
            $"Conferma modulo {role}", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes);

    // Known images used to identify the installed role before any erase: the three ARX images
    // of the SHA-256 verified package and the owner's catalogued original dumps.
    private IReadOnlyList<RoleSignature> BuildRoleSignatures()
    {
        var signatures = new List<RoleSignature>();
        foreach (PreparedFirmware prepared in _prepared.Values)
            signatures.Add(new HexRoleSignature(prepared.Target.Id, $"ARX {_manifest?.Version} verificato SHA-256", prepared.Image));
        signatures.AddRange(GoldenReferenceSignatures.Load(DesktopPaths.GoldenReferences,
            _history.GetBackups().Select(b => (b.Role, b.Sha256, b.BinPath)), msg => Log("WARN", "ROLE", msg)));
        return signatures;
    }

    private bool ConfirmRoleOverride(RoleIdentification identification, BackupResult backup) => Dispatcher.Invoke(() =>
        MessageBox.Show(this,
            $"Il contenuto del modulo non è stato riconosciuto ({identification.Describe()}).\n\n" +
            $"Backup preventivo verificato:\n{backup.BinPath}\nSHA-256 {backup.Sha256}\n\n" +
            "Proseguire solo se il modulo collegato è certamente quello scelto. Continuare?",
            "Ruolo non verificato", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes &&
        MessageBox.Show(this,
            "Seconda conferma: la scrittura cancellerà le pagine del firmware di un modulo non identificato. " +
            "Il ripristino richiede il backup indicato e una DFU funzionante. Confermi la scrittura?",
            "Conferma definitiva", MessageBoxButton.YesNo, MessageBoxImage.Stop, MessageBoxResult.No) == MessageBoxResult.Yes);

    private void CatalogSafetyBackup(BackupResult backup)
    {
        _history.AddBackup(backup.Role, backup.BinPath, backup.MetadataPath, backup.Sha256,
            backup.Size, DateTime.UtcNow, "pre-write");
        SendBackups();
    }

    private void ImportBackup(string role)
    {
        role = NormalizeRole(role);
        var dialog = new OpenFileDialog
        {
            Title = $"Importa backup {role}",
            Filter = "Backup AlfaRaceX (*.bin)|*.bin|Tutti i file (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        BackupResult imported = BackupRestoreService.ImportSnapshot(role, dialog.FileName, DesktopPaths.Backups);
        _history.AddBackup(imported.Role, imported.BinPath, imported.MetadataPath, imported.Sha256,
            imported.Size, DateTime.UtcNow, "imported");
        Log("INFO", "BACKUP", $"Importato backup {role}: {Path.GetFileName(dialog.FileName)}; copia verificata {imported.BinPath} ({imported.Sha256}).");
        SendBackups();
    }

    private Task PedalRaceXAsync(string port, int? mode, int? power) => RunExclusiveAsync("PEDALRACEX", async ct =>
    {
        try
        {
            var status = await Task.Run(() =>
            {
                using var transport = PedalTransportFactory(port);
                return mode.HasValue ? PedalRaceXProtocol.Apply(transport, mode.Value, power!.Value, ct)
                    : PedalRaceXProtocol.Read(transport, ct);
            }, ct);
            Post("pedalStatus", new { port, status, observedUtc = DateTime.UtcNow });
            Log("INFO", "PEDALRACEX", $"C1 {port}: modalità {status.Mode}, potenza {status.Power}, mappa {status.AppliedMap}, stato comunicazione {status.Communication}.");
            if (mode.HasValue) Log("INFO", "PEDALRACEX", "Configurazione volatile accettata da C1; leggere nuovamente lo stato per la risposta del modulo esterno. La potenza non dispone di readback separato.");
        }
        catch
        {
            Post("pedalUnavailable", new { port });
            throw;
        }
    });

    private async Task RunExclusiveAsync(string category, Func<CancellationToken, Task> work)
    {
        if (_operation is not null)
            throw new InvalidOperationException("È già in corso un'operazione. Attendi il completamento o annullala.");

        string operationId = _history.BeginOperation(category);
        _operation = new CancellationTokenSource();
        string outcome = "Failed";
        Post("busy", new { value = true, category });
        try
        {
            await work(_operation.Token);
            outcome = "Completed";
        }
        catch (OperationCanceledException)
        {
            outcome = "Cancelled";
            Log("WARN", category, "Operazione annullata.");
            Post("operationCancelled", new { category });
        }
        catch (Exception ex)
        {
            Log("ERROR", category, ex.Message);
            Post("operationFailed", new { category, message = ex.Message });
        }
        finally
        {
            try { _history.FinishOperation(operationId, outcome); }
            finally
            {
                _operation.Dispose();
                _operation = null;
                Post("busy", new { value = false, category });
                SendLogs();
            }
        }
    }

    private bool IsDisclaimerAccepted() =>
        string.Equals(
            _history.GetSetting("DisclaimerVersion"),
            DisclaimerVersion,
            StringComparison.Ordinal);

    private void AcceptDisclaimer()
    {
        string acceptedUtc = DateTime.UtcNow.ToString("O");
        _history.SetSetting("DisclaimerVersion", DisclaimerVersion);
        _history.SetSetting("DisclaimerAcceptedUtc", acceptedUtc);
        _history.AddEvent("INFO", "LEGAL", $"Disclaimer {DisclaimerVersion} accettato dall'utente.");
        Post("disclaimerAccepted", new { version = DisclaimerVersion, acceptedUtc });
    }

    private void SendBackups()
    {
        var items = _history.GetBackups().Select(b => new
        {
            id = b.Id,
            role = b.Role,
            fileName = Path.GetFileName(b.BinPath),
            path = b.BinPath,
            sha256 = b.Sha256,
            size = b.Size,
            createdUtc = b.CreatedUtc,
            source = b.Source,
            exists = File.Exists(b.BinPath)
        });
        Post("backups", items);
    }

    private void SendLogs()
    {
        Post("logs", _history.GetEvents().Select(x => new
        {
            id = x.Id,
            createdUtc = x.CreatedUtc,
            level = x.Level,
            category = x.Category,
            message = x.Message
        }));
    }

    private void Log(string level, string category, string message)
    {
        _history.AddEvent(level, category, message);
        Post("log", new { createdUtc = DateTime.UtcNow, level, category, message });
    }

    internal void Post(string type, object data)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Post(type, data));
            return;
        }
        if (Browser.CoreWebView2 is null)
            return;
        string json = JsonSerializer.Serialize(new { type, data });
        Browser.CoreWebView2.PostWebMessageAsJson(json);
    }

    private static string NormalizeRole(string role)
    {
        role = (role ?? string.Empty).Trim().ToUpperInvariant();
        if (role is not ("BH" or "C2" or "C1"))
            throw new ArgumentException("Ruolo modulo non valido.");
        return role;
    }

    private static string ReadString(JsonElement payload, string property)
    {
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty(property, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static long ReadLong(JsonElement payload, string property)
    {
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty(property, out JsonElement value) &&
            value.TryGetInt64(out long result))
            return result;
        throw new ArgumentException($"Parametro {property} non valido.");
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void OpenFileLocation(long id)
    {
        BackupRecord backup = _history.GetBackup(id)
            ?? throw new FileNotFoundException("Backup non presente nel catalogo.");
        if (File.Exists(backup.BinPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{backup.BinPath}\"") { UseShellExecute = true });
        else
            OpenFolder(Path.GetDirectoryName(backup.BinPath) ?? DesktopPaths.Backups);
    }

    private static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("URL esterno non consentito.");
        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }
}
