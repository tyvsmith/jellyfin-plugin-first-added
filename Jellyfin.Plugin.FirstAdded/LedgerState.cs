using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.FirstAdded;

public sealed class AddedRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public List<string> Keys { get; set; } = new();
    public DateTime FirstAddedUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeletionIntent? Deletion { get; set; }
    // Arr allocates a new database ID when a whole entry is added again.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? LastDeletionIds { get; set; }
}
// A whole-title deletion request is not proof that its files have disappeared.
public sealed class DeletionIntent
{
    public List<string> RequestedFolders { get; set; } = new();
    public List<string> KnownFolders { get; set; } = new();
    public string Scope { get; set; } = string.Empty;
    public DateTime RequestedUtc { get; set; }
    public DateTime? AbsentSinceUtc { get; set; }
}
public sealed class ItemObservation
{
    public string RecordId { get; set; } = string.Empty;
    public DateTime LastDateUtc { get; set; }
}
public sealed class DateWrite
{
    public string ItemId { get; set; } = string.Empty;
    public string RecordId { get; set; } = string.Empty;
    public DateTime OriginalDateUtc { get; set; }
    public DateTime AppliedDateUtc { get; set; }
    public DateTime? PreviousDateUtc { get; set; }
    public bool PendingWrite { get; set; }
    public bool PendingRollback { get; set; }
    public bool ManualOverride { get; set; }
}
public sealed class LedgerState
{
    public int Version { get; set; } = 1;
    public HashSet<Guid> PendingSeries { get; set; } = new();
    public HashSet<string> InitializedScopes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, AddedRecord> Records { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ItemObservation> Observations { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateWrite> Writes { get; set; } = new(StringComparer.Ordinal);
}
