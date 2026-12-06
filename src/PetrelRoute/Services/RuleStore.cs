using System.Text.Json;
using PetrelRoute.Models;

namespace PetrelRoute.Services;

/// <summary>规则的 JSON 持久化，写入采用临时文件替换，避免半截文件。</summary>
public sealed class RuleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private List<Rule> _rules = new();

    public RuleStore()
    {
        AppPaths.Ensure();
        Load();
    }

    public IReadOnlyList<Rule> All()
    {
        lock (_lock) return _rules.ToList();
    }

    public Rule? Find(string id)
    {
        lock (_lock) return _rules.FirstOrDefault(r => r.Id == id);
    }

    public Rule Upsert(Rule rule)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(rule.Id)) rule.Id = Guid.NewGuid().ToString("N")[..8];
            var idx = _rules.FindIndex(r => r.Id == rule.Id);
            if (idx >= 0) _rules[idx] = rule;
            else _rules.Add(rule);
            Save();
            return rule;
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            var n = _rules.RemoveAll(r => r.Id == id);
            if (n > 0) Save();
            return n > 0;
        }
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(_rules, JsonOptions);
        var tmp = AppPaths.RulesFile + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, AppPaths.RulesFile, overwrite: true);
    }

    private void Load()
    {
        if (!File.Exists(AppPaths.RulesFile)) return;
        try
        {
            var json = File.ReadAllText(AppPaths.RulesFile);
            _rules = JsonSerializer.Deserialize<List<Rule>>(json, JsonOptions) ?? new List<Rule>();
        }
        catch
        {
            _rules = new List<Rule>();
        }
    }
}
