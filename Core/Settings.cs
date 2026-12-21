using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Invoices;

public static class Storage
{
    public static readonly string DirectoryPath = Path.Combine(
        Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "invoice-renamer", "data");
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, RespectNullableAnnotations = true };

    public static T Read<T>(string path) where T : new() => File.Exists(path)
        ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException("数据为空，已停止写入") : new();

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

public record Segment(string T, string V)
{
    public override string ToString() => T == "field" ? Invoice.Labels.GetValueOrDefault(V, V) : V == " " ? "空格" : V;
}

public class Naming
{
    public List<Segment> Template { get; set; } = Preset("date invoice_no seller amount");
    public string Conflict { get; set; } = "suffix";
    public static List<Segment> Preset(string fields) => fields.Split(' ').SelectMany(k => new[] { new Segment("sep", "_"), new Segment("field", k) }).Skip(1).ToList();

    public string Render(Dictionary<string, string> fields)
    {
        var name = new StringBuilder();
        string separator = "";
        foreach (var part in Template)
        {
            if (part.T == "sep") separator = part.V;
            else if (fields.TryGetValue(part.V, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                if (name.Length > 0) name.Append(separator);
                name.Append(value.Trim());
                separator = "";
            }
        }
        return Renamer.Sanitize(name.ToString());
    }
}

public class Settings
{
    public record ExtractionOptions(string Mode = "hybrid");
    public record UiOptions(string Theme = "system");
    public ExtractionOptions Extraction { get; set; } = new();
    public UiOptions Ui { get; set; } = new();
    public Naming Naming { get; set; } = new();
    public LlmOptions Llm { get; set; } = new();

    public static Settings Load(string dir)
    {
        string path = Path.Combine(dir, "config.winui.json");
        var config = Storage.Read<Settings>(File.Exists(path) ? path : Path.Combine(dir, "config.json"));
        if (config.Naming.Template.Any(s => s is null || s.T is not ("field" or "sep")) || config.Llm.Keys.Values.Any(v => v is null))
            throw new InvalidDataException("配置内容无效");
        config.Llm.ProtectKeys();
        return config;
    }

    public void Save(string dir)
    {
        Llm.ProtectKeys();
        Storage.Write(Path.Combine(dir, "config.winui.json"), this);
    }
}

public record LlmOptions
{
    public string Provider { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string Model { get; set; } = "deepseek-chat";
    public int Timeout { get; set; } = 60;
    public Dictionary<string, string> Keys { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKey { get; set; }

    public static LlmOptions Defaults(string provider) => provider switch
    {
        "deepseek" => new(),
        "opencode" => new() { Provider = provider, BaseUrl = "https://opencode.ai/zen/go/v1", Model = "deepseek-v4-flash" },
        _ => new() { Provider = "custom", BaseUrl = "", Model = "" }
    };

    public void ChangeKey(string provider, string key)
    {
        if (key == "") Keys.Remove(provider);
        else Keys[provider] = "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
    }

    internal void ProtectKeys()
    {
        if (!string.IsNullOrEmpty(ApiKey) && string.IsNullOrEmpty(Keys.GetValueOrDefault(Provider))) Keys[Provider] = ApiKey;
        ApiKey = null;
        foreach (var (provider, value) in Keys.ToArray())
            if (!value.StartsWith("dpapi:") && !value.StartsWith("enc:")) ChangeKey(provider, value);
    }

    public string GetKey()
    {
        if (!Keys.TryGetValue(Provider, out var value) || value == "") return "";
        // Electron safeStorage envelopes are opaque. Keep them intact until the user replaces the key.
        if (value.StartsWith("dpapi:"))
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[6..]), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { }
        }
        throw new InvalidDataException("旧版或其他账户的 API Key 无法读取，请在设置中重新输入");
    }
}
