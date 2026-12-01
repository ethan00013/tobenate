import com.google.gson.*;
import java.io.*;
import java.nio.file.*;
import java.util.*;
import net.minecraft.SharedConstants;
import net.minecraft.core.BlockPos;
import net.minecraft.core.registries.BuiltInRegistries;
import net.minecraft.server.Bootstrap;
import net.minecraft.tags.FluidTags;
import net.minecraft.world.level.EmptyBlockGetter;
import net.minecraft.world.level.block.Block;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.phys.AABB;
import net.minecraft.world.phys.shapes.VoxelShape;

/** dumps every block state's collision data from the real 26.3 game code to json for the bot's physics. */
public class BlockDump {
    public static void main(String[] args) throws Exception {
        SharedConstants.tryDetectVersion();
        Bootstrap.bootStrap();
        List<String> shapeKeys = new ArrayList<>();
        Map<String, Integer> shapeIndex = new HashMap<>();
        JsonArray shapes = new JsonArray();
        List<Block> blocks = new ArrayList<>();
        Map<Block, Integer> blockIndex = new HashMap<>();
        JsonArray blockInfo = new JsonArray();
        int n = Block.BLOCK_STATE_REGISTRY.size();
        int[] stateShape = new int[n], stateBlock = new int[n], fluidKind = new int[n], fluidAmount = new int[n], flags = new int[n];
        for (int id = 0; id < n; id++) {
            BlockState s = Block.BLOCK_STATE_REGISTRY.byId(id);
            Block b = s.getBlock();
            Integer bi = blockIndex.get(b);
            if (bi == null) {
                bi = blocks.size(); blocks.add(b); blockIndex.put(b, bi);
                JsonObject o = new JsonObject();
                o.addProperty("name", BuiltInRegistries.BLOCK.getKey(b).getPath());
                o.addProperty("friction", b.getFriction());
                o.addProperty("speed", b.getSpeedFactor());
                o.addProperty("jump", b.getJumpFactor());
                blockInfo.add(o);
            }
            stateBlock[id] = bi;
            VoxelShape vs = s.getCollisionShape(EmptyBlockGetter.INSTANCE, BlockPos.ZERO);
            StringBuilder key = new StringBuilder();
            JsonArray boxes = new JsonArray();
            for (AABB a : vs.toAabbs()) {
                double[] v = {a.minX, a.minY, a.minZ, a.maxX, a.maxY, a.maxZ};
                JsonArray ja = new JsonArray();
                for (double d : v) { ja.add(d); key.append(d).append(','); }
                boxes.add(ja);
            }
            Integer si = shapeIndex.get(key.toString());
            if (si == null) { si = shapes.size(); shapeIndex.put(key.toString(), si); shapes.add(boxes); }
            stateShape[id] = si;
            var fs = s.getFluidState();
            if (!fs.isEmpty()) {
                // by fluid type: tags (FluidTags.WATER) are not bound when the registries are booted without a data pack
                var ft = fs.getType();
                fluidKind[id] = ft.isSame(net.minecraft.world.level.material.Fluids.WATER) ? 1
                    : ft.isSame(net.minecraft.world.level.material.Fluids.LAVA) ? 2 : 3;
                fluidAmount[id] = fs.getAmount();
                // falling flag is a property of the fluid state; encode in bit 0 of flags
                if (fs.hasProperty(net.minecraft.world.level.material.FlowingFluid.FALLING) && fs.getValue(net.minecraft.world.level.material.FlowingFluid.FALLING)) flags[id] |= 1;
            }
            if (s.isAir()) flags[id] |= 2;
            // climbable is a tag too (unbound here): list the vanilla climbable blocks by name
            String bn = BuiltInRegistries.BLOCK.getKey(b).getPath();
            if (bn.equals("ladder") || bn.equals("vine") || bn.equals("scaffolding") || bn.endsWith("_vines") || bn.endsWith("_vines_plant")
                || bn.equals("twisting_vines") || bn.equals("weeping_vines") || bn.equals("cave_vines") || bn.equals("cave_vines_plant")) flags[id] |= 4;
        }
        JsonObject root = new JsonObject();
        root.addProperty("version", SharedConstants.getCurrentVersion().id());
        root.addProperty("stateCount", n);
        root.add("shapes", shapes);
        root.add("blocks", blockInfo);
        Gson g = new Gson();
        root.add("stateShape", g.toJsonTree(stateShape));
        root.add("stateBlock", g.toJsonTree(stateBlock));
        root.add("fluidKind", g.toJsonTree(fluidKind));
        root.add("fluidAmount", g.toJsonTree(fluidAmount));
        root.add("flags", g.toJsonTree(flags));
        Files.writeString(Path.of(args[0]), g.toJson(root));
        System.out.println("dumped " + n + " states, " + shapes.size() + " shapes, " + blocks.size() + " blocks");
    }
}
