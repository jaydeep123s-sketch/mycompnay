using System.IO;
using System.Text.Json;

namespace OverlayApp.Services;

public class ChatHistoryEntry
{
    public string Role { get; set; } = "Assistant";
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// Persists the Q&amp;A history to disk so it survives app restarts. Reads/writes happen off the
/// UI thread (callers wrap Save in Task.Run) — file I/O on the UI thread is exactly the kind of
/// unpredictable-latency operation that causes visible hitches in an always-on-top overlay.
/// </summary>
public static class ChatHistoryService
{
    private static readonly string FolderPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OverlayApp");

    private static readonly string FilePath = Path.Combine(FolderPath, "history.json");

    // Keep the file (and the UI on next launch) from growing without bound over months of use.
    public const int MaxEntries = 200;

    public static List<ChatHistoryEntry> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var entries = JsonSerializer.Deserialize<List<ChatHistoryEntry>>(json);
                if (entries != null) return entries;
            }
        }
        catch
        {
            // Corrupt or unreadable history file — start fresh rather than crashing on launch.
        }
        return new List<ChatHistoryEntry>();
    }

    /// <summary>Call this from a background thread (Task.Run) — it does synchronous file I/O.</summary>
    public static void Save(List<ChatHistoryEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            var json = JsonSerializer.Serialize(entries);
            File.WriteAllText(FilePath, json);
        }
        catch
        {
            // Best-effort persistence — a failed save shouldn't interrupt the conversation.
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch
        {
            // ignore
        }
    }
}
