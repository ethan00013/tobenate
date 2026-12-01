using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the dragon fight: the sword on a perched dragon's head.</summary>
public sealed partial class DragonTask
{
    /// <summary>
    /// the sword on the perched dragon's head. its wings throw (and while flying hurt) anything within 6 blocks ahead
    /// or behind its body and 10 to the sides (EnderDragon.knockBack on the inflated wing boxes), the head hurts what
    /// is within 1.5 of it, and the head is 6.5 in front of the body: so stand about 2 blocks straight in front of the
    /// head. while it looks about it turns to face the nearest player, so that spot comes round to us.
    /// </summary>
    private TaskStatus Melee(Brain brain, TrackedEntity dragon, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        AbortShot(bot);
        var head = HeadOf(dragon).Add(0, 0.5, 0);
        double a = dragon.YRot * Math.PI / 180.0;
        double fx = Math.Sin(a), fz = -Math.Cos(a);   // the way it faces
        double rx = pos.X - dragon.Position.X, rz = pos.Z - dragon.Position.Z;
        double ahead = rx * fx + rz * fz, side = rx * -fz + rz * fx;
        var spot = new Vec3(head.X + fx * 2.2, pos.Y, head.Z + fz * 2.2);
        _doing = $"hitting its head ({dragon.Health:F0} hp)";
        bot.Hotbar.HoldWeapon();
        // never walk into its breath to get there
        if (InBreath(bot, spot, 0.5))
        {
            _doing = "waiting for the breath by its head to clear";
            if (InBreath(bot, pos, 2) || ahead < 7 && Math.Abs(side) < 11) RunTo(bot, SafeSpot(bot, dragon), ref input);
            else if (!PastEnderman(bot, head)) bot.Look.LookAtPoint(head);
            return TaskStatus.Running;
        }
        double toSpot = Math.Sqrt(Mth.Square(spot.X - pos.X) + Mth.Square(spot.Z - pos.Z));
        if (toSpot > 0.7)
        {
            // inside the wing zone (beside or behind it): out the front first, then in
            Vec3 go = ahead < 7.5 && Math.Abs(side) < 11
                ? new Vec3(dragon.Position.X + fx * 11 + -fz * side * 0.3, pos.Y, dragon.Position.Z + fz * 11 + fx * side * 0.3)
                : spot;
            float yaw = Mth.YawTo(go.X - pos.X, go.Z - pos.Z);
            bot.Look.LookAtAngles(yaw, 10);
            bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 40;
            bool go2 = facing && _safeStep(1);
            input = input with { Forward = go2, Sprint = go2 && toSpot > 2.5, Jump = go2 && bot.Body.HorizontalCollision && bot.Body.OnGround };
            return TaskStatus.Running;
        }
        bot.Look.LookAtPoint(head);
        double reach = head.DistanceTo(bot.Body.EyePosition);
        if (reach < 4.0 && bot.Items.AttackStrength >= 0.92f && bot.Look.RemainingDegrees < 20f)
        {
            // the head part's entity id is the dragon's + 1 (the body takes a quarter of the damage)
            bot.Inventory.FlushSelected();
            bot.Send(Net.Packets.PlayPackets.Attack(dragon.Id + 1));
            bot.Send(Net.Packets.PlayPackets.Punch());
            Log.Combat($"hit the dragon's head (dragon hp {dragon.Health:F0}, mine {bot.Status.Health:F0}, reach {reach:F1})");
            bot.Items.NoteExternalAttack();
        }
        return TaskStatus.Running;
    }
}
