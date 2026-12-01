import com.google.gson.*;
import java.nio.file.*;
import java.util.*;
import net.minecraft.SharedConstants;
import net.minecraft.core.Holder;
import net.minecraft.core.HolderSet;
import net.minecraft.core.Registry;
import net.minecraft.core.component.DataComponents;
import net.minecraft.core.registries.BuiltInRegistries;
import net.minecraft.server.Bootstrap;
import net.minecraft.world.entity.EntityType;
import net.minecraft.world.entity.ai.attributes.Attributes;
import net.minecraft.world.item.BlockItem;
import net.minecraft.world.item.Item;
import net.minecraft.world.item.ItemStack;
import net.minecraft.world.item.Items;
import net.minecraft.world.item.component.Tool;
import net.minecraft.world.level.block.Block;
import net.minecraft.world.level.block.state.BlockState;

/**
 * dumps the game knowledge the bot reasons with, straight from the real 26.3 registries:
 * items (stack size, durability, tool rules, food, armor, weapon stats), blocks (hardness, tool requirement, item form),
 * per state flags / properties, entity types, and the id order of the static registries the protocol references.
 * recipes, tags and loot tables are plain json inside the jar and are extracted by extract_data.py.
 */
public class GameDump {
    static <T> JsonArray names(Registry<T> reg) {
        JsonArray a = new JsonArray();
        for (int i = 0; i < reg.size(); i++) a.add(reg.getKey(reg.byId(i)).getPath());
        return a;
    }

    static JsonElement holderSet(HolderSet<Block> set) {
        var key = set.unwrapKey();
        if (key.isPresent()) return new JsonPrimitive("#" + key.get().location().getPath());
        JsonArray a = new JsonArray();
        for (Holder<Block> h : set) a.add(BuiltInRegistries.BLOCK.getKey(h.value()).getPath());
        return a;
    }

    /** a boss bar field anywhere up the class chain (the wither; the dragon's lives in its fight). */
    static boolean bossBar(Class<?> c) {
        for (; c != null && c != Object.class; c = c.getSuperclass())
            for (var f : c.getDeclaredFields())
                if (net.minecraft.world.BossEvent.class.isAssignableFrom(f.getType())) return true;
        return false;
    }

    public static void main(String[] args) throws Exception {
        SharedConstants.tryDetectVersion();
        Bootstrap.bootStrap();
        // item components are bound by data component initializers that need a registry lookup (like the data generator)
        net.minecraft.core.HolderLookup.Provider lookup = net.minecraft.data.registries.VanillaRegistries.createWorldLookup();
        BuiltInRegistries.DATA_COMPONENT_INITIALIZERS.build(lookup).forEach(p -> p.apply());
        JsonObject root = new JsonObject();
        root.addProperty("version", SharedConstants.getCurrentVersion().id());

        // ---- items
        JsonArray items = new JsonArray();
        for (int id = 0; id < BuiltInRegistries.ITEM.size(); id++) {
            Item item = BuiltInRegistries.ITEM.byId(id);
            ItemStack st = new ItemStack(item);
            JsonObject o = new JsonObject();
            o.addProperty("id", id);
            o.addProperty("name", BuiltInRegistries.ITEM.getKey(item).getPath());
            o.addProperty("stack", st.getMaxStackSize());
            if (st.isDamageableItem()) o.addProperty("durability", st.getMaxDamage());
            if (item instanceof BlockItem bi) o.addProperty("block", BuiltInRegistries.BLOCK.getKey(bi.getBlock()).getPath());

            // furnace fuel: ticks it burns (200 per item smelted). a referenced (data driven) value is left out
            var fuel = st.get(DataComponents.COOKING_FUEL);
            if (fuel != null && fuel.burnTime() instanceof net.minecraft.world.level.storage.loot.providers.number.ints.ResolvableInt.Constant c)
                o.addProperty("burnTicks", c.value());
            else if (fuel != null) o.addProperty("burnRef", fuel.burnTime().toString());

            Tool tool = st.get(DataComponents.TOOL);
            if (tool != null) {
                JsonObject t = new JsonObject();
                t.addProperty("defaultSpeed", tool.defaultMiningSpeed());
                t.addProperty("damagePerBlock", tool.damagePerBlock());
                JsonArray rules = new JsonArray();
                for (Tool.Rule r : tool.rules()) {
                    JsonObject ro = new JsonObject();
                    ro.add("blocks", holderSet(r.blocks()));
                    r.speed().ifPresent(s -> ro.addProperty("speed", s));
                    r.correctForDrops().ifPresent(c -> ro.addProperty("correct", c));
                    rules.add(ro);
                }
                t.add("rules", rules);
                o.add("tool", t);
            }
            var food = st.get(DataComponents.FOOD);
            if (food != null) {
                JsonObject f = new JsonObject();
                f.addProperty("nutrition", food.nutrition());
                f.addProperty("saturation", food.saturation());
                f.addProperty("alwaysEat", food.canAlwaysEat());
                var cons = st.get(DataComponents.CONSUMABLE);
                if (cons != null) {
                    f.addProperty("seconds", cons.consumeSeconds());
                    f.addProperty("effects", !cons.onConsumeEffects().isEmpty());
                }
                o.add("food", f);
            }
            var eq = st.get(DataComponents.EQUIPPABLE);
            if (eq != null) o.addProperty("slot", eq.slot().getName());
            var mods = st.get(DataComponents.ATTRIBUTE_MODIFIERS);
            if (mods != null) {
                for (var e : mods.modifiers()) {
                    String attr = null;
                    if (e.attribute().is(Attributes.ARMOR)) attr = "armor";
                    else if (e.attribute().is(Attributes.ARMOR_TOUGHNESS)) attr = "toughness";
                    else if (e.attribute().is(Attributes.ATTACK_DAMAGE)) attr = "attackDamage";
                    else if (e.attribute().is(Attributes.ATTACK_SPEED)) attr = "attackSpeed";
                    if (attr != null) o.addProperty(attr, e.modifier().amount());
                }
            }
            items.add(o);
        }
        root.add("items", items);

        // ---- blocks
        JsonArray blocks = new JsonArray();
        for (int id = 0; id < BuiltInRegistries.BLOCK.size(); id++) {
            Block b = BuiltInRegistries.BLOCK.byId(id);
            BlockState d = b.defaultBlockState();
            JsonObject o = new JsonObject();
            o.addProperty("name", BuiltInRegistries.BLOCK.getKey(b).getPath());
            o.addProperty("hardness", b.defaultDestroyTime());
            if (d.requiresCorrectToolForDrops()) o.addProperty("needsTool", true);
            Item asItem = b.asItem();
            if (asItem != Items.AIR) o.addProperty("item", BuiltInRegistries.ITEM.getKey(asItem).getPath());
            o.addProperty("firstState", Block.BLOCK_STATE_REGISTRY.getId(b.getStateDefinition().getPossibleStates().get(0)));
            o.addProperty("defaultState", Block.BLOCK_STATE_REGISTRY.getId(d));
            // its colour on a map (MapColor of the default state): what the dashboard's block view paints it with
            o.addProperty("mapColor", b.defaultMapColor().col);
            if (!d.canOcclude()) o.addProperty("seeThrough", true);
            blocks.add(o);
        }
        root.add("blocks", blocks);

        // ---- per state: flags (1 replaceable, 2 has block entity, 4 solid render) and property string
        int n = Block.BLOCK_STATE_REGISTRY.size();
        int[] flags = new int[n];
        JsonArray props = new JsonArray();
        for (int i = 0; i < n; i++) {
            BlockState s = Block.BLOCK_STATE_REGISTRY.byId(i);
            int f = 0;
            if (s.canBeReplaced()) f |= 1;
            if (s.hasBlockEntity()) f |= 2;
            if (s.isSolidRender()) f |= 4;
            flags[i] = f;
            StringBuilder sb = new StringBuilder();
            s.getValues().forEach(v -> { if (sb.length() > 0) sb.append(','); sb.append(v.toString()); });
            props.add(sb.toString());
        }
        root.add("stateFlags", new Gson().toJsonTree(flags));
        root.add("stateProps", props);

        // ---- entity types
        JsonArray ents = new JsonArray();
        // EntityType.getBaseClass says Entity for all of them: the real class is the type argument of the EntityTypes
        // field that holds it (EntityType<Zombie> ZOMBIE)
        Map<EntityType<?>, Class<?>> classes = new HashMap<>();
        for (var f : net.minecraft.world.entity.EntityTypes.class.getFields()) {
            if (!(f.get(null) instanceof EntityType<?> et)) continue;
            if (f.getGenericType() instanceof java.lang.reflect.ParameterizedType pt
                && pt.getActualTypeArguments()[0] instanceof Class<?> k) classes.put(et, k);
        }
        for (int id = 0; id < BuiltInRegistries.ENTITY_TYPE.size(); id++) {
            EntityType<?> t = BuiltInRegistries.ENTITY_TYPE.byId(id);
            JsonObject o = new JsonObject();
            o.addProperty("id", id);
            o.addProperty("name", BuiltInRegistries.ENTITY_TYPE.getKey(t).getPath());
            o.addProperty("width", t.getWidth());
            o.addProperty("height", t.getHeight());
            o.addProperty("category", t.getCategory().getName());
            o.addProperty("fireImmune", t.fireImmune());
            o.addProperty("peaceful", t.isAllowedInPeaceful());
            // what the mob is, from its class: the interfaces the game itself uses to decide who attacks whom
            Class<?> c = classes.getOrDefault(t, net.minecraft.world.entity.Entity.class);
            JsonArray kinds = new JsonArray();
            if (net.minecraft.world.entity.LivingEntity.class.isAssignableFrom(c)) kinds.add("living");
            if (net.minecraft.world.entity.monster.Enemy.class.isAssignableFrom(c)) kinds.add("enemy");
            if (net.minecraft.world.entity.NeutralMob.class.isAssignableFrom(c)) kinds.add("neutral");
            if (net.minecraft.world.entity.monster.RangedAttackMob.class.isAssignableFrom(c)
                || net.minecraft.world.entity.monster.CrossbowAttackMob.class.isAssignableFrom(c)) kinds.add("ranged");
            if (net.minecraft.world.entity.monster.Creeper.class.isAssignableFrom(c)) kinds.add("explodes");
            // spiders attack only in the dark (Spider.SpiderTargetGoal: light level dependent value < 0.5)
            if (net.minecraft.world.entity.monster.spider.Spider.class.isAssignableFrom(c)) kinds.add("dark_hunter");
            if (net.minecraft.world.entity.monster.piglin.AbstractPiglin.class.isAssignableFrom(c)) kinds.add("piglin");
            if (net.minecraft.world.entity.animal.Animal.class.isAssignableFrom(c)) kinds.add("animal");
            if (net.minecraft.world.entity.projectile.Projectile.class.isAssignableFrom(c)) kinds.add("projectile");
            if (bossBar(c)) kinds.add("boss");
            o.add("kinds", kinds);
            if (t.getDefaultLootTable().isPresent()) o.addProperty("loot", t.getDefaultLootTable().get().identifier().getPath());
            // base attributes (DefaultAttributes): how tough it is and how hard it hits
            if (net.minecraft.world.entity.ai.attributes.DefaultAttributes.hasSupplier(t)) {
                @SuppressWarnings("unchecked")
                var sup = net.minecraft.world.entity.ai.attributes.DefaultAttributes.getSupplier(
                    (EntityType<? extends net.minecraft.world.entity.LivingEntity>) t);
                JsonObject at = new JsonObject();
                for (var a : new Object[][] {
                    { "max_health", Attributes.MAX_HEALTH }, { "attack_damage", Attributes.ATTACK_DAMAGE },
                    { "movement_speed", Attributes.MOVEMENT_SPEED }, { "follow_range", Attributes.FOLLOW_RANGE },
                    { "armor", Attributes.ARMOR }, { "flying_speed", Attributes.FLYING_SPEED } }) {
                    @SuppressWarnings("unchecked")
                    var h = (Holder<net.minecraft.world.entity.ai.attributes.Attribute>) a[1];
                    if (sup.hasAttribute(h)) at.addProperty((String) a[0], sup.getBaseValue(h));
                }
                o.add("attributes", at);
            }
            var placement = net.minecraft.world.entity.SpawnPlacements.getPlacementType(t);
            for (var f : net.minecraft.world.entity.SpawnPlacementTypes.class.getFields())
                if (f.get(null) == placement) o.addProperty("placement", f.getName().toLowerCase());
            ents.add(o);
        }
        root.add("entities", ents);

        // ---- static registries referenced by id on the wire
        JsonObject regs = new JsonObject();
        regs.add("data_component_type", names(BuiltInRegistries.DATA_COMPONENT_TYPE));
        regs.add("menu", names(BuiltInRegistries.MENU));
        regs.add("mob_effect", names(BuiltInRegistries.MOB_EFFECT));
        regs.add("attribute", names(BuiltInRegistries.ATTRIBUTE));
        regs.add("potion", names(BuiltInRegistries.POTION));
        root.add("registries", regs);

        Files.writeString(Path.of(args[0]), new Gson().toJson(root));
        System.out.println("dumped " + items.size() + " items, " + blocks.size() + " blocks, " + n + " states, " + ents.size() + " entity types");
    }
}
