import com.google.gson.*;
import java.lang.reflect.*;
import java.nio.file.*;
import java.util.*;
import net.minecraft.client.model.geom.*;
import net.minecraft.client.model.geom.builders.*;
import org.joml.*;

/**
 * dumps the game's entity models (LayerDefinitions.createRoots, baked: every cube's faces with their texture
 * coordinates, in the model's resting pose) for the dashboard's world view. local use only.
 * output: { "zombie:main": { "w": 64, "h": 64, "quads": [[x,y,z,u,v, x,y,z,u,v, ...4 corners], ...] } }
 * positions are model pixels after the parts' resting transforms (the renderer flips y and scales by 1/16).
 */
public class EntityModels {
    static Field field(Class<?> c, String n) throws Exception { Field f = c.getDeclaredField(n); f.setAccessible(true); return f; }

    public static void main(String[] args) throws Exception {
        net.minecraft.SharedConstants.tryDetectVersion();
        Map<ModelLayerLocation, LayerDefinition> roots = LayerDefinitions.createRoots();
        Field matF = field(LayerDefinition.class, "material");
        Field cubesF = field(ModelPart.class, "cubes"), kidsF = field(ModelPart.class, "children");
        JsonObject out = new JsonObject();
        for (var e : roots.entrySet()) {
            try {
                LayerDefinition def = e.getValue();
                Object mat = matF.get(def);
                int w = (int) field(mat.getClass(), "xTexSize").get(mat), h = (int) field(mat.getClass(), "yTexSize").get(mat);
                ModelPart root = def.bakeRoot();
                JsonArray quads = new JsonArray();
                walk(root, new Matrix4f(), quads, cubesF, kidsF, w, h);
                JsonObject o = new JsonObject();
                o.addProperty("w", w); o.addProperty("h", h); o.add("quads", quads);
                ModelLayerLocation loc = e.getKey();
                out.add(loc.model().getPath() + ":" + loc.layer(), o);
            } catch (Throwable t) {
                System.out.println("skipped " + e.getKey() + ": " + t);
            }
        }
        Files.writeString(Path.of(args[0]), new Gson().toJson(out));
        System.out.println("dumped " + out.size() + " model layers");
    }

    @SuppressWarnings("unchecked")
    static void walk(ModelPart p, Matrix4f parent, JsonArray quads, Field cubesF, Field kidsF, int w, int h) throws Exception {
        if (!p.visible) return;
        Matrix4f m = new Matrix4f(parent).translate(p.x, p.y, p.z);
        if (p.xRot != 0 || p.yRot != 0 || p.zRot != 0) m.rotate(new Quaternionf().rotationZYX(p.zRot, p.yRot, p.xRot));
        if (p.xScale != 1 || p.yScale != 1 || p.zScale != 1) m.scale(p.xScale, p.yScale, p.zScale);
        if (!p.skipDraw)
            for (ModelPart.Cube c : (List<ModelPart.Cube>) cubesF.get(p))
                for (ModelPart.Polygon poly : c.polygons) {
                    JsonArray q = new JsonArray();
                    for (ModelPart.Vertex v : poly.vertices()) {
                        Vector3f pos = m.transformPosition(new Vector3f(v.x(), v.y(), v.z()));
                        q.add(r(pos.x)); q.add(r(pos.y)); q.add(r(pos.z)); q.add(r(v.u())); q.add(r(v.v()));
                    }
                    quads.add(q);
                }
        for (ModelPart k : ((Map<String, ModelPart>) kidsF.get(p)).values()) walk(k, m, quads, cubesF, kidsF, w, h);
    }

    static float r(float f) { return java.lang.Math.round(f * 1000f) / 1000f; }
}
