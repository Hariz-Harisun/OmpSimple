using System.Text.Json;

namespace OmpSimple.Email;

public sealed class ProcessedStore
{
    private sealed class State
    {
        public HashSet<string> Hashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly string _path;
    private readonly State _state;

    public ProcessedStore(string path)
    {
        _path = path;
        _state = Load(path);
    }

    public bool Contains(string hash) => _state.Hashes.Contains(hash);

    public void Add(string hash)
    {
        if (!_state.Hashes.Add(hash)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _path, overwrite: true);
    }

    private static State Load(string path)
    {
        if (!File.Exists(path)) return new State();
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State(); }
        catch (JsonException) { return new State(); }
    }
}