namespace Tobenate.Data;

/// <summary>static facts about a block type (hardness, tool requirement, item form, state range).</summary>
public sealed class BlockData
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    /// <summary>BlockBehaviour.destroyTime; -1 = unbreakable (bedrock, portals...).</summary>
    public float Hardness { get; init; }
    /// <summary>requiresCorrectToolForDrops: nothing drops unless the held tool is correct for it.</summary>
    public bool NeedsTool { get; init; }
    public string? Item { get; init; }
    public int FirstState { get; init; }
    public int DefaultState { get; init; }
    /// <summary>the block's colour on a map (MapColor.col, 0xRRGGBB; 0 = none, like air and glass).</summary>
    public int MapColor { get; init; }
    /// <summary>does not hide what is behind it (leaves, glass, water): !BlockState.canOcclude.</summary>
    public bool SeeThrough { get; init; }

    public bool Unbreakable => Hardness < 0;
    public override string ToString() => Name;
}
