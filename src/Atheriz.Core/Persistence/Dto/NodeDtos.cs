
namespace Atheriz.Core.Persistence.Dto;

// Node persistence DTOs (moved from Globals/NodeHandler.cs per file-organization hygiene).
internal sealed record NodeDto
{
    public Coord Coord { get; set; }
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Desc { get; set; } = "";
    public string Theme { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string? LegendDesc { get; set; }
    public List<NodeLink> Links { get; set; } = [];
    public Dictionary<string,string> Nouns { get; set; } = new();
    public int Id { get; set; }
    public HashSet<int> Scripts { get; set; } = new();
    public string? ObjectType { get; set; }
    public int ObjectTypeVersion { get; set; } = 1;
    public bool IsTickable { get; set; }
    public double TickSeconds { get; set; } = 1.0;
    public bool CanHear { get; set; }
    public LocationRef Home { get; set; } = LocationRef.NullLocation.Instance;
    public double OpenAttenuation { get; set; } = 10.0;
    public double EnclosedAttenuation { get; set; } = 20.0;
    public double AmbientSoundLevel { get; set; } = 5.0;
    public List<LockDefDto> Locks { get; set; } = [];
    public Dictionary<string, JsonElement> Extra { get; set; } = new();

    // Centralized null backfill mirroring GameObjectDtoSerializer.Migrate: an
    // explicit JSON null overwrites the property initializers above, and old
    // saves may omit collections — restore defaults instead of throwing downstream.
    // Non-null collections keep their deserialized comparer (only nulls backfill).
    internal void Migrate()
    {
        Name ??= "";
        DisplayName ??= "";
        Desc ??= "";
        Theme ??= "";
        Symbol ??= "";
        Links ??= [];
        Nouns ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Scripts ??= [];
        if (ObjectTypeVersion <= 0) ObjectTypeVersion = 1;
        if (TickSeconds <= 0) TickSeconds = 1.0;
        Home ??= LocationRef.NullLocation.Instance;
        Locks ??= [];
        Extra ??= new();
    }
}
