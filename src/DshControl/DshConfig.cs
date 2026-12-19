using System.Text.Encodings.Web;
using System.Text.Json;

namespace DshControl;

public sealed class DshConfig
{
    public string WorkingDirectory { get; set; } = "";

    public List<string> DshArgs { get; set; } = new() { "web", "--no-open" };

    public string DshUrl { get; set; } = "http://127.0.0.1:3080";

    /// <summary>Optional explicit node.exe path. Empty means auto-detect.</summary>
    public string NodePath { get; set; } = "";

    /// <summary>
    /// Optional explicit DSH launcher. May point at lib\bin.js, dsh.cmd, dsh.exe or dsh.ps1.
    /// Empty means auto-detect from PATH and the npm global prefix.
    /// </summary>
    public string DshScriptPath { get; set; } = "";

    /// <summary>Optional DSH_HOME override. Empty inherits the user's normal DSH home.</summary>
    public string DshHome { get; set; } = "";

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "dsh-control.json");

    public static DshConfig LoadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            var created = new DshConfig
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            created.Normalize();
            created.Save(path);
            return created;
        }

        string json = File.ReadAllText(path);
        return Parse(json);
    }

    public static DshConfig Parse(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        var config = JsonSerializer.Deserialize<DshConfig>(json, options)
                     ?? throw new InvalidDataException("配置文件为空。");
        config.Normalize();
        return config;
    }

    public void CopyFrom(DshConfig source)
    {
        WorkingDirectory = source.WorkingDirectory ?? "";
        DshArgs = (source.DshArgs ?? new List<string>()).ToList();
        DshUrl = source.DshUrl ?? "";
        NodePath = source.NodePath ?? "";
        DshScriptPath = source.DshScriptPath ?? "";
        DshHome = source.DshHome ?? "";
        Normalize();
    }

    public void Normalize()
    {
        WorkingDirectory = (WorkingDirectory ?? "").Trim();
        if (WorkingDirectory.Length == 0)
        {
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        DshArgs = (DshArgs ?? new List<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToList();
        if (DshArgs.Count == 0)
        {
            DshArgs = new List<string> { "web", "--no-open" };
        }

        DshUrl = (DshUrl ?? "").Trim();
        if (!Uri.TryCreate(DshUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            DshUrl = "http://127.0.0.1:3080";
        }

        NodePath = (NodePath ?? "").Trim();
        DshScriptPath = (DshScriptPath ?? "").Trim();
        DshHome = (DshHome ?? "").Trim();
    }

    public void Save(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(this, options) + Environment.NewLine);
    }
}
