using System.Text.Json;
using System.Text.Json.Nodes;
using Quota.Core;

internal static class SidebarGroupSyncRegression
{
    private const string Sidebar = "sidebar-custom-sections-v3";
    private const string SourceScope = "electron-owner-atoms:source-owner";
    private const string TargetScope = "electron-owner-atoms:target-owner";
    private const string Catalog = "{\"graphics\":{\"id\":\"graphics\",\"rootPaths\":[\"C:/Graphics\"]},\"paper\":{\"id\":\"paper\",\"rootPaths\":[\"D:/Paper\"]},\"kept\":{\"id\":\"kept\",\"rootPaths\":[\"D:/Kept\"]},\"pinned\":{\"id\":\"pinned\",\"rootPaths\":[\"D:/Pinned\"]}}";
    private const string Source = """
        {"source":{"sections":[
            {"id":"old-course","name":"Course","hostSectionIds":{"local":"shared-id","ssh":"ignore"},"itemKeys":["codex:project:graphics","codex:project:kept","codex:project:pinned","codex:project:deleted","chatgpt:project:private","codex:thread:private"]},
            {"id":"old-paper","name":"论文","hostSectionIds":{"local":"paper-host","ssh":"ignore"},"itemKeys":["codex:project:paper"]}]}}
        """;
    private const string Target = """
        {"target":{"sections":[
            {"id":"new-course","name":"My courses","hostSectionIds":{"local":"shared-id"},"itemKeys":["codex:thread:retained"]},
            {"id":"other","name":"Other","itemKeys":["codex:project:kept","chatgpt:project:retained"]}],
            "sectionOrder":["pinned","custom:new-course","custom:other"],"collapsedSectionIds":["other"],"otherField":{"keep":true}},
         "unrelated-workspace":{"untouched":true}}
        """;

    public static Task Run(string root)
    {
        Require(JsonSerializer.Deserialize<WidgetSettings>("{}")!.SyncSidebarProjectGroups, "old settings enable syncing by default");
        Require(!JsonSerializer.Deserialize<WidgetSettings>("{\"SyncSidebarProjectGroups\":false}")!.SyncSidebarProjectGroups, "explicit opt-out persists");
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;

        var home = Path.Combine(root, "sidebar");
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, CodexSidebarGroupSync.DatabaseName);
        using var fixture = new SessionDatabaseFixture(path);
        Require(Apply() == SidebarGroupSyncResult.Unavailable, "an unsupported Codex schema is not modified");
        fixture.Execute("CREATE TABLE settings (scope TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(scope,key)) WITHOUT ROWID");
        using var db = new CodexSidebarGroupSync.SidebarDatabase(path);
        Set(SourceScope, Sidebar, Source);
        Set(TargetScope, Sidebar, Target);
        Set("global", "local-projects", Catalog);
        Set("global", "pinned-project-ids", "[\"pinned\"]");
        Set(TargetScope, "another-setting", "keep this");

        Require(Apply(target: "unknown") == SidebarGroupSyncResult.Unavailable, "do not invent an uninitialised account's owner scope");
        Set("electron-owner-atoms:duplicate", Sidebar, Target);
        Require(Apply() == SidebarGroupSyncResult.Unavailable, "ambiguous account matches are not modified");
        db.Execute("DELETE FROM settings WHERE scope = ?", "electron-owner-atoms:duplicate");
        var probes = 0;
        Require(Apply(() => ++probes == 2) == SidebarGroupSyncResult.DesktopRunning && Read(TargetScope, Sidebar) == Target,
            "if the desktop reopens before commit, leave the preferences unchanged");

        Require(Apply() == SidebarGroupSyncResult.Applied, "copy missing registrations");
        var after = Read(TargetScope, Sidebar);
        var json = JsonNode.Parse(after)!;
        var target = json["target"]!;
        var sections = target["sections"]!.AsArray();
        Require(sections.Count == 3, "add a missing section but reuse the matching local section even after its name was edited");
        Require(Items(sections[0]).SequenceEqual(["codex:thread:retained", "codex:project:graphics"]), "retain target chats and ignore unregistered, cloud and pinned items");
        Require(Items(sections[1]).SequenceEqual(["codex:project:kept", "chatgpt:project:retained"]), "do not change an existing assignment");
        Require((string?)sections[2]!["name"] == "论文" && Items(sections[2]).SequenceEqual(["codex:project:paper"])
            && (string?)sections[2]!["hostSectionIds"]!["local"] == "paper-host"
            && sections[2]!["hostSectionIds"]!["ssh"] is null, "copy only the local host link for a new section");
        Require((string?)target["sectionOrder"]![3] == "custom:" + (string?)sections[2]!["id"] && (string?)target["collapsedSectionIds"]![0] == "other",
            "leave target sidebar order and collapsed state in place");
        Require((bool?)target["otherField"]!["keep"] == true && (bool?)json["unrelated-workspace"]!["untouched"] == true
            && Read(SourceScope, Sidebar) == Source && Read(TargetScope, "another-setting") == "keep this", "no writes to other preferences or accounts");
        Require(Apply() == SidebarGroupSyncResult.Unchanged && Read(TargetScope, Sidebar) == after, "a second switch does not rewrite the preferences");
        return Task.CompletedTask;

        SidebarGroupSyncResult Apply(Func<bool>? running = null, string target = "target") =>
            CodexSidebarGroupSync.ApplyToDatabase(home, "source", target, running ?? (() => false));
        void Set(string scope, string key, string value) => db.Execute("INSERT INTO settings VALUES (?,?,?)", scope, key, value);
        string Read(string scope, string key) => db.Read("SELECT scope, value FROM settings WHERE scope = ? AND key = ?", scope, key).Single().Value;
    }

    private static IEnumerable<string?> Items(JsonNode? section) => section!["itemKeys"]!.AsArray().Select(node => (string?)node);
    private static void Require(bool match, string message) { if (!match) throw new InvalidOperationException(message); }
}
