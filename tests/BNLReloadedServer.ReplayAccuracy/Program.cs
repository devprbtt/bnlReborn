using System.Numerics;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

// Human aim baseline for server bots, read from recorded matches.
//
//   dotnet run -c Release -- <catalogue.json> <replay dir or file>... [--json out.json]
//
// An attempt is a hero's cast whose first shot leaves within AttemptDegrees of an enemy hero's midpoint (the
// nearest such hero is the intended target). It is a hit when that hero takes damage from the caster, while the
// caster still holds the same gear, within HitWindow seconds; each damage event credits at most one attempt
// (oldest first; damage arriving in the same recorded frame from the same caster to the same target is one cast's
// bullets and credits once). Attempts and hits are per cast, not per bullet. Casts aimed at nothing in particular (blocks, structures, spray) are not attempts.
// The same definition is used by the server bot aim gate (ServerBotFixture), so the two numbers compare.
const float AttemptDegrees = 6f, HitWindow = 1.5f, MaxDistance = 80f;
float[] bands = [0f, 10f, 20f, 35f, 60f, MaxDistance];

var catalogue = (ServerCatalogue)Databases.Catalogue;
catalogue.Replicate(JsonSerializer.Deserialize<List<Card>>(File.ReadAllText(args[0]), JsonHelper.DefaultSerializerSettings)!);
string? jsonOut = null;
var inputs = new List<string>();
for (var i = 1; i < args.Length; i++)
{
    if (args[i] == "--json") { jsonOut = args[++i]; continue; }
    if (Directory.Exists(args[i])) inputs.AddRange(Directory.GetFiles(args[i], "*.bnlreplay"));
    else inputs.Add(args[i]);
}

string Name(Key key) => catalogue.GetCard(key)?.Id ?? key.ToString();
var stats = new Dictionary<(string Gear, byte Tool, int Band, bool Moving), (int Attempts, int Hits)>();
var replays = 0;

foreach (var file in inputs.OrderBy(f => f))
{
    try { Read(file); replays++; }
    catch (Exception e) { Console.Error.WriteLine($"skip {Path.GetFileName(file)}: {e.GetType().Name} {e.Message}"); }
}

void Read(string file)
{
    var units = new Dictionary<uint, (Key Hero, TeamType Team, float Mid)>();
    var position = new Dictionary<uint, Vector3>();
    var moving = new Dictionary<uint, bool>();
    var gear = new Dictionary<uint, Key>();
    var pending = new List<(uint Caster, uint Target, Key Gear, byte Tool, int Band, bool Moving, uint At)>();
    var lastCredit = (Source: 0u, Target: 0u, At: uint.MaxValue);   // the bullets of one cast land in the same frame
    using var reader = new ReplayReader(file);
    while (reader.Next() is { } record)
    {
        if (record.Kind is not (MatchRecorder.KindStream or MatchRecorder.KindLoad)) continue;
        using var input = new BinaryReader(new MemoryStream(record.Data));
        while (input.BaseStream.Position < input.BaseStream.Length)
        {
            var length = input.Read7BitEncodedInt();
            var end = input.BaseStream.Position + length;
            if (length < 2 || end > input.BaseStream.Length) break;
            var service = input.ReadByte();
            var message = input.ReadByte();
            if (service == 6)
            {
                try { Packet(message, input, record.OffsetMs); }
                catch (Exception e) when (e is IOException or ArgumentException or OverflowException or IndexOutOfRangeException or KeyNotFoundException) { }
            }
            input.BaseStream.Position = end;
        }
    }

    void Packet(byte message, BinaryReader input, uint at)
    {
        switch (message)
        {
            case 10:
            {
                var id = input.ReadUInt32();
                var init = UnitInit.ReadRecord(input);
                if (init.PlayerId == null || catalogue.GetCard<CardUnit>(init.Key)?.Data is not UnitDataPlayer) return;
                var size = catalogue.GetCard<CardUnit>(init.Key)?.Size;
                units[id] = (init.Key, init.Team, (size?.y ?? 2) * 0.5f);
                if (init.Transform != null) position[id] = init.Transform.Position;
                break;
            }
            case 12: { var id = input.ReadUInt32(); units.Remove(id); break; }
            case 11:
            {
                var id = input.ReadUInt32();
                var update = UnitUpdate.ReadRecord(input);
                if (update.CurrentGear is { } g) gear[id] = g;
                break;
            }
            case 13:
            {
                var id = input.ReadUInt32();
                input.ReadUInt64();
                var t = ZoneTransform.ReadRecord(input);
                position[id] = t.Position;
                var v = ZoneTransformHelper.ToVector3(t.LocalVelocity);
                moving[id] = v.X * v.X + v.Z * v.Z > 1f;   // horizontal: grounded clients report a downward Y
                break;
            }
            case 18:
            {
                var id = input.ReadUInt32();
                var cast = CastData.ReadRecord(input);
                if (!units.TryGetValue(id, out var caster) || !gear.TryGetValue(id, out var held) || cast.Shots is not { Count: > 0 }) return;
                var dir = cast.Shots[0].TargetPos - cast.ShotPos;
                if (dir.LengthSquared() < 1e-4f) return;
                dir = Vector3.Normalize(dir);
                uint? best = null; var bestAngle = AttemptDegrees; var bestDistance = 0f;
                foreach (var (other, info) in units)
                {
                    if (info.Team == caster.Team || !position.TryGetValue(other, out var p)) continue;
                    var to = p + Vector3.UnitY * info.Mid - cast.ShotPos;
                    var d = to.Length();
                    if (d < 0.5f || d > MaxDistance) continue;
                    var angle = MathF.Acos(Math.Clamp(Vector3.Dot(dir, to / d), -1f, 1f)) * 180f / MathF.PI;
                    if (angle < bestAngle) { bestAngle = angle; best = other; bestDistance = d; }
                }
                if (best == null) return;
                var band = Array.FindLastIndex(bands, b => bestDistance >= b);
                pending.Add((id, best.Value, held, cast.ToolIndex, band, moving.GetValueOrDefault(best.Value), at));
                var k = (Name(held), cast.ToolIndex, band, moving.GetValueOrDefault(best.Value));
                var s = stats.GetValueOrDefault(k); stats[k] = (s.Attempts + 1, s.Hits);
                break;
            }
            case 68:
            {
                var info = DamageInfo.ReadRecord(input);
                if (info.SourceUnitId is not { } source) return;
                if (lastCredit == (source, info.TargetUnitId, at)) return;
                pending.RemoveAll(p => at - p.At > HitWindow * 1000);
                var index = pending.FindIndex(p => p.Caster == source && p.Target == info.TargetUnitId &&
                                                   gear.GetValueOrDefault(source) == p.Gear);
                if (index < 0) return;
                var p = pending[index];
                pending.RemoveAt(index);
                lastCredit = (source, info.TargetUnitId, at);
                var k = (Name(p.Gear), p.Tool, p.Band, p.Moving);
                var s = stats[k]; stats[k] = (s.Attempts, s.Hits + 1);
                break;
            }
        }
    }
}

Console.WriteLine($"replays read: {replays} of {inputs.Count}");
string Band(int i) => $"{bands[i]:0}-{bands[i + 1]:0}m";
var rows = new List<object>();
foreach (var group in stats.GroupBy(s => (s.Key.Gear, s.Key.Tool)).OrderBy(g => g.Key.Gear).ThenBy(g => g.Key.Tool))
{
    var attempts = group.Sum(s => s.Value.Attempts);
    if (attempts < 50) continue;
    var hits = group.Sum(s => s.Value.Hits);
    var cells = new List<string>();
    for (var b = 0; b < bands.Length - 1; b++)
    foreach (var mv in new[] { false, true })
    {
        var (a, h) = stats.GetValueOrDefault((group.Key.Gear, group.Key.Tool, b, mv));
        if (a >= 20) cells.Add($"{Band(b)}{(mv ? " moving" : " still")} {100f * h / a:0}% ({a})");
        rows.Add(new { gear = group.Key.Gear, tool = group.Key.Tool, band = Band(b), moving = mv, attempts = a, hits = h });
    }
    Console.WriteLine($"{group.Key.Gear} #{group.Key.Tool}: {100f * hits / attempts:0.0}% of {attempts} | {string.Join(" | ", cells)}");
}
if (jsonOut != null) File.WriteAllText(jsonOut, JsonSerializer.Serialize(new { replays, attemptDegrees = AttemptDegrees, hitWindow = HitWindow, rows },
    new JsonSerializerOptions { WriteIndented = true }));
