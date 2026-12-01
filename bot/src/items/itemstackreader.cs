using Tobenate.Data;
using Tobenate.Nbt;
using Tobenate.Net.Io;

namespace Tobenate.Items;

/// <summary>thrown when an item carries a data component this reader cannot decode.</summary>
public sealed class UnsupportedComponentException(string component) : Exception("cannot decode item component " + component)
{
    public string Component { get; } = component;
}

/// <summary>
/// reads ItemStack.OPTIONAL_STREAM_CODEC: count, item id and the DataComponentPatch. clientbound patches are not
/// length prefixed, so every component the server can put on an item has to be decoded to find the next one
/// (codecs from core/component/DataComponents.java and the component classes in world/item/component).
/// </summary>
public static class ItemStackReader
{
    private static string[] ComponentNames => GameData.Registries["data_component_type"];

    public static ItemStack Read(PacketReader r)
    {
        int count = r.ReadVarInt();
        if (count <= 0) return ItemStack.Empty;
        int item = r.ReadVarInt();
        return ReadPatch(r, item, count);
    }

    /// <summary>ItemStackTemplate.STREAM_CODEC: item, count, patch (used inside containers / bundles).</summary>
    private static ItemStack ReadTemplate(PacketReader r)
    {
        int item = r.ReadVarInt();
        int count = r.ReadVarInt();
        return ReadPatch(r, item, count);
    }

    private static ItemStack ReadPatch(PacketReader r, int item, int count)
    {
        int added = r.ReadVarInt();
        int removed = r.ReadVarInt();
        if (added == 0 && removed == 0) return new ItemStack(item, count);

        int damage = 0, maxDamage = 0;
        string? name = null;
        Dictionary<string, int>? ench = null;
        for (int i = 0; i < added; i++)
        {
            int type = r.ReadVarInt();
            string c = (uint)type < (uint)ComponentNames.Length ? ComponentNames[type] : "#" + type;
            switch (c)
            {
                case "damage": damage = r.ReadVarInt(); break;
                case "max_damage": maxDamage = r.ReadVarInt(); break;
                case "custom_name":
                    name = Text.TextComponent.ToPlain(NbtReader.ReadNetwork(r));
                    break;
                case "enchantments":
                    ench = ReadEnchantments(r);
                    break;
                default:
                    SkipComponent(r, c);
                    break;
            }
        }
        for (int i = 0; i < removed; i++) r.ReadVarInt();
        return new ItemStack(item, count)
        {
            Damage = damage, MaxDamageOverride = maxDamage, CustomName = name,
            Enchantments = ench ?? ItemStack.NoEnchantments
        };
    }

    private static Dictionary<string, int> ReadEnchantments(PacketReader r)
    {
        int n = r.ReadVarInt();
        var d = new Dictionary<string, int>(n);
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadVarInt();
            int level = r.ReadVarInt();
            d[SyncedRegistries.Name("enchantment", id)] = level;
        }
        return d;
    }

    // ------------------------------------------------------------------ skipping

    private static void Nbt(PacketReader r) => NbtReader.ReadNetwork(r);
    private static void Str(PacketReader r) => r.ReadString();

    private static void List(PacketReader r, Action<PacketReader> element)
    {
        int n = r.ReadVarInt();
        for (int i = 0; i < n; i++) element(r);
    }

    private static void Optional(PacketReader r, Action<PacketReader> value)
    {
        if (r.ReadBool()) value(r);
    }

    /// <summary>ByteBufCodecs.holder: 0 = inline value, otherwise registry id + 1.</summary>
    private static void Holder(PacketReader r, Action<PacketReader> direct)
    {
        if (r.ReadVarInt() == 0) direct(r);
    }

    /// <summary>ByteBufCodecs.holderSet: varint n; 0 = tag name follows, else n-1 registry ids.</summary>
    private static void HolderSet(PacketReader r)
    {
        int n = r.ReadVarInt();
        if (n == 0) { r.ReadString(); return; }
        for (int i = 0; i < n - 1; i++) r.ReadVarInt();
    }

    private static void MobEffectDetails(PacketReader r)
    {
        r.ReadVarInt(); r.ReadVarInt(); r.ReadBool(); r.ReadBool(); r.ReadBool();
        Optional(r, MobEffectDetails);
    }

    private static void SoundEvent(PacketReader r) =>
        Holder(r, x => { x.ReadString(); Optional(x, y => y.ReadFloat()); });   // sound event

    private static void FireworkExplosion(PacketReader r)
    {
        r.ReadVarInt();                           // shape
        List(r, x => x.ReadInt());                // colors
        List(r, x => x.ReadInt());                // fade colors
        r.ReadBool(); r.ReadBool();               // trail, twinkle
    }

    private static void SkipComponent(PacketReader r, string c)
    {
        switch (c)
        {
            // ---- unit
            case "unbreakable": case "creative_slot_lock": case "glider":
                break;
            // ---- single numbers / flags / ids
            case "max_stack_size": case "repair_cost": case "rarity": case "enchantable": case "map_id":
            case "map_post_processing": case "ominous_bottle_amplifier": case "base_color":
            case "villager/variant": case "wolf/variant": case "wolf/sound_variant": case "wolf/collar":
            case "fox/variant": case "salmon/size": case "parrot/variant": case "tropical_fish/pattern":
            case "tropical_fish/base_color": case "tropical_fish/pattern_color": case "mooshroom/variant":
            case "rabbit/variant": case "pig/variant": case "pig/sound_variant": case "cow/variant": case "cow/sound_variant":
            case "chicken/variant": case "chicken/sound_variant": case "zombie_nautilus/variant": case "frog/variant":
            case "horse/variant": case "llama/variant": case "axolotl/variant": case "cat/variant": case "cat/sound_variant":
            case "cat/collar": case "sheep/color": case "shulker/color": case "cushion/color":
            case "painting/variant":
                r.ReadVarInt();
                break;
            case "dyed_color": case "map_color":
                r.ReadInt();
                break;
            case "minimum_attack_charge": case "potion_duration_scale":
                r.ReadFloat();
                break;
            case "enchantment_glint_override":
                r.ReadBool();
                break;
            case "item_model": case "tooltip_style": case "note_block_sound":
                Str(r);
                break;
            // ---- nbt / text
            case "custom_data": case "bucket_entity_data": case "item_name":
                Nbt(r);
                break;
            case "lore":
                List(r, Nbt);
                break;
            case "stored_enchantments":
                ReadEnchantments(r);
                break;
            case "tooltip_display":
                r.ReadBool();
                List(r, x => x.ReadVarInt());
                break;
            case "custom_model_data":
                List(r, x => x.ReadFloat());
                List(r, x => x.ReadBool());
                List(r, Str);
                List(r, x => x.ReadInt());
                break;
            case "attribute_modifiers":
                List(r, x =>
                {
                    x.ReadVarInt();                          // attribute
                    x.ReadString(); x.ReadDouble(); x.ReadVarInt();   // modifier id, amount, operation
                    x.ReadVarInt();                          // slot group
                    int display = x.ReadVarInt();            // display type: 0 default, 1 hidden, 2 override text
                    if (display == 2) Nbt(x);
                });
                break;
            case "potion_contents":
                Optional(r, x => x.ReadVarInt());
                Optional(r, x => x.ReadInt());
                List(r, x => { x.ReadVarInt(); MobEffectDetails(x); });
                Optional(r, Str);
                break;
            case "suspicious_stew_effects":
                List(r, x => { x.ReadVarInt(); x.ReadVarInt(); });
                break;
            case "food":
                r.ReadVarInt(); r.ReadFloat(); r.ReadBool();
                break;
            case "use_cooldown":
                r.ReadFloat();
                Optional(r, Str);
                break;
            case "use_effects":
                r.ReadBool(); r.ReadBool(); r.ReadFloat();
                break;
            case "repairable":
                HolderSet(r);
                break;
            case "trim":
                Holder(r, x => { Str(x); Nbt(x); });   // trim material: palette id + description
                Holder(r, x => { Str(x); Nbt(x); x.ReadBool(); });   // trim pattern
                break;
            case "provides_trim_material":
                Holder(r, x => { Str(x); Nbt(x); });   // trim material
                break;
            case "provides_banner_patterns":
                HolderSet(r);
                break;
            case "banner_patterns":
                List(r, x => { Holder(x, y => { Str(y); Str(y); }); x.ReadVarInt(); });   // banner pattern, dye colour
                break;
            case "container":
                List(r, x => Optional(x, y => ReadTemplate(y)));
                break;
            case "bundle_contents": case "charged_projectiles":
                List(r, x => ReadTemplate(x));
                break;
            case "block_state":
                List(r, x => { x.ReadString(); x.ReadString(); });
                break;
            case "firework_explosion":
                FireworkExplosion(r);
                break;
            case "fireworks":
                r.ReadVarInt();
                List(r, FireworkExplosion);
                break;
            case "lodestone_tracker":
                Optional(r, x => { x.ReadString(); x.ReadLong(); });
                r.ReadBool();
                break;
            case "pot_decorations":
                List(r, x => x.ReadVarInt());
                break;
            case "writable_book_content":
                List(r, x => { Str(x); Optional(x, Str); });
                break;
            case "written_book_content":
                Str(r); Optional(r, Str);                 // title (filterable string)
                Str(r);                                   // author
                r.ReadVarInt();                           // generation
                List(r, x => { Nbt(x); Optional(x, Nbt); });   // pages (filterable components)
                r.ReadBool();                             // resolved
                break;
            case "break_sound":
                SoundEvent(r);
                break;
            default:
                throw new UnsupportedComponentException(c);
        }
    }
}
