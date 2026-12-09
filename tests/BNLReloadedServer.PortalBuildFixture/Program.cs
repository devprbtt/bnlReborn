using System.Linq.Expressions;
using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using Octree;

int checks = 0;
void Check(bool pass, string label) { if (!pass) throw new Exception("FAIL " + label); checks++; Console.WriteLine("PASS " + label); }
var catalogue = (ServerCatalogue)Databases.Catalogue;
var portal = new CardUnit { Id = "fixture_portal", Data = new UnitDataPortal(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.Center };
var hero = new CardUnit { Id = "fixture_hero", Data = new UnitDataPlayer(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom };
var device = new CardUnit { Id = "fixture_device", Data = new UnitDataCommon(), Size = new Vector3s(1, 1, 1), PivotType = UnitPivotType.Center };
var build = new CardBlock { Id = "fixture_build", BlockId = 2, Solid = true, CanStayInAir = true, Passable = BlockPassableType.None };
var brick = new CardBlock { Id = "fixture_brick", BlockId = 3, Solid = true, Passable = BlockPassableType.None };
var slope = new CardBlock { Id = "fixture_slope", BlockId = 4, Solid = true, CanStayInAir = true,
    Passable = BlockPassableType.None, Visual = new BlockVisual { Type = BlockVisualType.Slope } };
var orbs = new[] { "unit_projectile_djinn_heavy_orb", "unit_projectile_djinn_heavy_orb_speed_ball" }
    .Select(id => new CardUnit { Id = id, Data = new UnitDataProjectile(), Size = new Vector3s(1, 1, 1) })
    .ToArray();
catalogue.Replicate([portal, hero, device, build, brick, slope, ..orbs,
    new CardBlock { Id = "fixture_air", BlockId = 0, Replaceable = true, Passable = BlockPassableType.Any },
    new CardBlock { Id = "fixture_ground", BlockId = 1, Solid = true, CanStayInAir = true, Passable = BlockPassableType.None }]);
var constructor = typeof(UnitUpdater).GetConstructors().Single(c => c.GetParameters().Length == 20);
var updater = (UnitUpdater)constructor.Invoke(constructor.GetParameters().Select(p => {
    var invoke = p.ParameterType.GetMethod("Invoke")!;
    return (object)Expression.Lambda(p.ParameterType, Expression.Default(invoke.ReturnType),
        invoke.GetParameters().Select(a => Expression.Parameter(a.ParameterType, a.Name))).Compile();
}).ToArray());
Unit Make(CardUnit card, Vector3 position, bool player = false, bool crouching = false, TeamType team = TeamType.Team1) {
    var unit = new Unit(1, new UnitInit { Key = card.Key, Team = team, PlayerId = player ? 1u : null }, updater);
    var transform = ZoneTransformHelper.ToZoneTransform(position, Quaternion.Identity);
    transform.IsCrouch = crouching;
    unit.Transform = transform;
    return unit;
}
MapBinary Map(Unit unit, bool supportGround = false, Vector3s? extraSupport = null, bool slopedSupport = false) {
    var bytes = new byte[8 * 8 * 8 * 6];
    if (supportGround) BitConverter.TryWriteBytes(bytes.AsSpan(((4 * 8 + 1) * 8 + 4) * 6, 2), (ushort)1);
    if (extraSupport is { } pos)
    {
        var offset = ((pos.x * 8 + pos.y) * 8 + pos.z) * 6;
        BitConverter.TryWriteBytes(bytes.AsSpan(offset, 2), slopedSupport ? slope.BlockId : (ushort)1);
        if (slopedSupport) bytes[offset + 3] = 1;
    }
    var map = new MapBinary(3, bytes.Zip(0).ToArray(), new Vector3s(8,8,8), -1,
        new MapUpdater((_,_)=>{}, (_,_)=>{}, _=>{}, _=>true));
    map.Units = new BoundsOctreeEx<Unit>(16, new Vector3(4), 1, 1);
    var size = unit.PlayerId.HasValue
        ? new Vector3(.5f, unit.Transform.IsCrouch ? .9f : 1.9f, .5f)
        : unit.UnitCard!.Size!.Value.ToVector3();
    map.Units.Add(unit, new BoundingBox(unit.GetMidpoint(), size - UnitSizeHelper.ImprecisionVector));
    return map;
}
var portalUnit = Make(portal, new Vector3(4.5f,3.5f,4.5f));
var map = Map(portalUnit);
var support = new Vector3s(4,2,4);
Check(map.GetContainedInUnit(portalUnit).Contains(support), "reproduce centered portal combat bounds overlapping support cell");
Check(map.AddBlock(build.Key, support, support + Vector3s.Down, Direction2D.Left, null).ContainsKey(support),
    "block directly below portal can be placed");
map = Map(portalUnit, supportGround: true);
Check(map.AddBlock(brick.Key, support, support + Vector3s.Down, Direction2D.Left, null).ContainsKey(support),
    "ordinary supported brick beneath portal passes production stability and occupancy checks");
map = Map(portalUnit);
Check(map.AddBlock(brick.Key, support, support + Vector3s.Down, Direction2D.Left, null).Count == 0,
    "unsupported brick is still rejected");
foreach (var cell in new[] { new Vector3s(4,3,4), new Vector3s(4,4,4) }) {
    map = Map(portalUnit);
    Check(map.AddBlock(build.Key, cell, cell + Vector3s.Down, Direction2D.Left, null).Count == 0,
        "portal occupied cell remains blocked: " + cell);
}
foreach (var cell in new[] { new Vector3s(3,3,4), new Vector3s(5,3,4), new Vector3s(4,3,3), new Vector3s(4,3,5) }) {
    map = Map(portalUnit);
    Check(map.AddBlock(build.Key, cell, cell + Vector3s.Down, Direction2D.Left, null).ContainsKey(cell),
        "adjacent portal cell remains buildable: " + cell);
}
var body = new Vector3s(4,2,4);
map = Map(Make(hero, new Vector3(4.5f,2,4.5f), true));
Check(map.AddBlock(build.Key, body, body + Vector3s.Down, Direction2D.Left, null).Count == 0,
    "player self-embedding remains rejected");
map = Map(Make(device, new Vector3(4.5f,2.5f,4.5f)));
Check(map.AddBlock(build.Key, body, body + Vector3s.Down, Direction2D.Left, null).Count == 0,
    "ordinary device occupancy remains rejected");

foreach (var orb in orbs)
{
    var orbUnit = Make(orb, body.ToVector3() + new Vector3(.5f));
    var orbMap = Map(orbUnit, supportGround: true);
    Check(orbMap.GetContainedInUnit(orbUnit).Contains(body), orb.Id + " still occupies the combat cell");
    Check(orbMap.AddBlock(brick.Key, body, body + Vector3s.Down, Direction2D.Left, null).ContainsKey(body),
        "ordinary supported brick can be placed through " + orb.Id);
}

var ceiling = new Vector3s(4,4,4);
var sideSupport = ceiling + Vector3s.Left;
foreach (var team in new[] { TeamType.Team1, TeamType.Team2 })
{
    foreach (var crouching in new[] { false, true })
    {
        var feet = new Vector3(4.5f, crouching ? 3.1f : 2.1f, 4.5f);
        map = Map(Make(hero, feet, true, crouching, team), extraSupport: sideSupport);
        Check(map.AddBlock(brick.Key, ceiling, sideSupport, Direction2D.Left, null).ContainsKey(ceiling),
            $"allow supported solid above the {team} player at head contact, crouching={crouching}");

        map = Map(Make(hero, feet + Vector3.UnitY * .2f, true, crouching, team), extraSupport: sideSupport);
        Check(map.AddBlock(brick.Key, ceiling, sideSupport, Direction2D.Left, null).Count == 0,
            $"reject supported solid when the {team} player enters the cell, crouching={crouching}");
    }
}
map = Map(Make(hero, new Vector3(3.5f, 4f, 4.5f), true), extraSupport: sideSupport, slopedSupport: true);
Check(map.AddBlock(brick.Key, ceiling, sideSupport, Direction2D.Left, null).Count == 0,
    "placement still refuses to reshape an occupied sloped support");
Check(map[sideSupport].VData != 0, "rejected placement preserves the support slope");
Console.WriteLine($"PASS {checks} portal and solid placement checks");
