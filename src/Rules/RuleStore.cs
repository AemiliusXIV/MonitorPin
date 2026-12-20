using System.Text.Json;

namespace MonitorPin.Rules;

/// <summary>
/// Loads and saves the config, and watches the file so a hand-edit hot-reloads
/// the running engine. A file that can't be read is never written over without
/// keeping a copy of it first.
/// </summary>
public sealed class RuleStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _dir;
    private readonly string _path;
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;

    // What we last read or wrote, so our own saves aren't mistaken for an edit.
    private string? _lastText;

    // Set while the file on disk holds something we haven't been able to read.
    private bool _locked;
    private bool _damaged;

    public AppConfig Config { get; private set; } = new();

    /// <summary>True when rules.json was absent at Load time (fresh install / new machine).</summary>
    public bool WasFreshInstall { get; private set; }

    /// <summary>Fired when the config was replaced from disk, possibly on a background thread.</summary>
    public event Action? Changed;

    /// <summary>Something went wrong that the user should hear about.</summary>
    public event Action<string>? Problem;

    public RuleStore(string? folder = null)
    {
        _dir = folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MonitorPin");
        _path = Path.Combine(_dir, "rules.json");
    }

    public void Load()
    {
        if (!File.Exists(_path))
        {
            WasFreshInstall = true;
            Save(); // seed the file so there's something to watch and edit
            return;
        }

        // At sign-in a backup or virus scanner can hold the file for a moment.
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (TryRead()) return;
            if (!_locked) break;
            Thread.Sleep(200);
        }

        Problem?.Invoke(_locked
            ? "Your rules file is in use by another program, so no rules are active yet."
            : "Your rules file is damaged, so MonitorPin started without rules. The old file will be kept as a copy.");
    }

    /// <summary>Read the file into Config. Leaves Config alone if that fails.</summary>
    private bool TryRead()
    {
        try
        {
            string text = File.ReadAllText(_path);
            var cfg = JsonSerializer.Deserialize<AppConfig>(text, JsonOpts)
                      ?? throw new JsonException("The file is empty.");
            cfg.FillGaps();
            Config = cfg;
            _lastText = text;
            _locked = _damaged = false;
            return true;
        }
        catch (JsonException ex)
        {
            _locked = false;
            _damaged = true;
            Diagnostics.Log.Line($"[config] rules.json can't be parsed: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _locked = true;
            Diagnostics.Log.Line($"[config] rules.json can't be opened: {ex.Message}");
        }
        return false;
    }

    public void Save()
    {
        bool recovered = false;
        lock (_gate)
        {
            try
            {
                // We never got to see the real rules. Pick them up now instead of
                // replacing them with whatever we have in memory.
                if (_locked)
                {
                    recovered = TryRead();
                    if (_locked) throw new IOException("The rules file is still in use by another program.");
                }

                if (!recovered) Write();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log.Line($"[config] save failed: {ex.Message}");
                Problem?.Invoke("Your last change couldn't be saved. " + ex.Message);
            }
        }

        if (recovered)
        {
            Diagnostics.Log.Line("[config] rules.json is readable again, loaded it");
            Changed?.Invoke();
            Problem?.Invoke("Your rules are loaded again. If you just changed something, please make that change once more.");
        }
    }

    private void Write()
    {
        Directory.CreateDirectory(_dir);
        if (_damaged)
        {
            File.Copy(_path, Path.Combine(_dir, $"rules-damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
            _damaged = false;
        }

        // Write beside it and swap, so a crash or power cut can't leave half a file.
        string text = JsonSerializer.Serialize(Config, JsonOpts);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, text);
        _lastText = text;
        File.Move(temp, _path, overwrite: true);
    }

    public void StartWatching()
    {
        try
        {
            _watcher = new FileSystemWatcher(_dir, "rules.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            _watcher.Changed += (_, _) => OnFileTouched();
            _watcher.Created += (_, _) => OnFileTouched();
            _watcher.Renamed += (_, _) => OnFileTouched(); // editors that save by swapping files
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Line($"[config] not watching for edits: {ex.Message}");
        }
    }

    private void OnFileTouched()
    {
        Thread.Sleep(120); // let the writer finish
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path) || File.ReadAllText(_path) == _lastText) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // still being written; another event follows
            }

            if (!TryRead()) return;
        }
        Changed?.Invoke();
    }

    public void Dispose() => _watcher?.Dispose();
}
