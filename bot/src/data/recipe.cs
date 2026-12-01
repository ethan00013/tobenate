namespace Tobenate.Data;

public enum RecipeKind { Shaped, Shapeless, Smelting, Blasting, Smoking, Campfire }

/// <summary>
/// a crafting or furnace recipe from the game's data pack (data/recipes.json). every ingredient is a list of
/// item names that are all accepted in that place.
/// </summary>
public sealed class Recipe
{
    public string Name { get; init; } = "";
    public RecipeKind Kind { get; init; }
    public string Result { get; init; } = "";
    public int Count { get; init; } = 1;

    // shaped: Grid[row][col], null = empty cell
    public int Width { get; init; }
    public int Height { get; init; }
    public string[]?[][]? Grid { get; init; }

    // shapeless
    public List<string[]>? Ingredients { get; init; }

    // furnace family
    public string[]? Input { get; init; }
    public int CookTicks { get; init; } = 200;

    public bool IsCrafting => Kind is RecipeKind.Shaped or RecipeKind.Shapeless;
    public bool IsSmelting => Kind == RecipeKind.Smelting;

    /// <summary>needs the 3x3 grid of a crafting table (does not fit the 2x2 inventory grid).</summary>
    public bool NeedsTable => Kind == RecipeKind.Shaped ? Width > 2 || Height > 2 : Kind == RecipeKind.Shapeless && Ingredients!.Count > 4;

    /// <summary>every ingredient slot, one entry per item used per craft.</summary>
    public IEnumerable<string[]> AllIngredients()
    {
        if (Kind == RecipeKind.Shaped)
        {
            foreach (var row in Grid!)
                foreach (var cell in row)
                    if (cell != null) yield return cell;
        }
        else if (Kind == RecipeKind.Shapeless)
        {
            foreach (var i in Ingredients!) yield return i;
        }
        else if (Input != null) yield return Input;
    }

    public override string ToString() => Name;
}
