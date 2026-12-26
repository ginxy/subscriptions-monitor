using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Subscriptions;

public sealed class Integration(string settings, string helper)
{
    JsonObject Hook => new() { ["type"] = "command", ["command"] = $"\"{helper}\"", ["stack_with_default"] = true };
    public string Status()
    {
        if (!File.Exists(settings)) return "No settings";
        var cfg = JsonNode.Parse(File.ReadAllBytes(settings))!.AsObject();
        if (!cfg.ContainsKey("statusLine")) return "Off";
        return JsonNode.DeepEquals(cfg["statusLine"], Hook) ? "Enabled" : "Custom command";
    }

    public void Set(bool enable)
    {
        var original = File.ReadAllText(settings);
        var cfg = JsonNode.Parse(original)!.AsObject();
        if (cfg.ContainsKey("statusLine") && !JsonNode.DeepEquals(cfg["statusLine"], Hook))
            throw new InvalidOperationException("A different Antigravity status line is configured. It was left intact.");
        if (enable == cfg.ContainsKey("statusLine")) return;
        if (enable && (!File.Exists(helper) || helper.IndexOfAny("&|<>^%!\r\n".ToCharArray()) >= 0))
            throw new InvalidOperationException("Build the capture tool in a folder without shell metacharacters first.");
        var pos = original.IndexOf('{') + 1;
        var entry = "\n  \"statusLine\": " + Hook.ToJsonString();
        string updated;
        if (enable)
        {
            updated = original.Insert(pos, entry + (cfg.Count > 0 ? "," : ""));
            cfg["statusLine"] = Hook;
        }
        else
        {
            cfg.Remove("statusLine");
            // Remove a one-line hook, including the original validation helper's formatting.
            int end = original.IndexOf('\n', pos + 1);
            if (original.AsSpan(pos).StartsWith("\n  \"statusLine\": ") && end > pos &&
                original.AsSpan(pos, end-pos).TrimEnd().EndsWith(cfg.Count > 0 ? "}," : "}"))
                updated = original.Remove(pos, end - pos);
            else if (original.AsSpan(pos).StartsWith(entry))
                updated = original.Remove(pos, entry.Length + (cfg.Count > 0 ? 1 : 0));
            else
                updated = cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }
        if (!JsonNode.DeepEquals(cfg, JsonNode.Parse(updated))) throw new IOException("Settings format changed.");
        string temp = settings + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllText(temp, updated, new UTF8Encoding(false));
            if (original != File.ReadAllText(settings)) throw new IOException("Settings changed. Please retry.");
            File.Move(temp, settings, true);
        }
        finally { File.Delete(temp); }
    }
}
