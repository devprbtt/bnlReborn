using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Servers;
using BNLReloadedServer.ServerTypes;

// Usage: ReplayCardRemapFixture <live catalogue json> <replay recorded before a gear card was deleted>
// Default inputs: the 2026-12-01 live catalogue, in which gear_ninja_katana_and_teleport_bloody_bleeding and its
// bleed effects are deleted, and replay BNL-AEA540971DDB6E70 (Tiki Tower), where Wolfirin's Juan carries that katana.
var checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("ok  " + label); }

var input = Path.Combine(Path.GetTempPath(), "replay-card-remap-catalogue-" + Guid.NewGuid().ToString("N") + ".json");
File.Copy(args[0], input);
File.SetAttributes(input, FileAttributes.Normal);
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(input).Deserialize<List<Card>>()!);
File.Delete(input);
Card? Lookup(Key key) => Databases.Catalogue.GetCard(key);

var katanaBb = new Key("gear_ninja_katana_and_teleport_bloody_bleeding");
var katana = new Key("gear_ninja_katana_and_teleport");
var shuko = new Key("gear_ninja_shuko");
var shurikenBb = new Key("gear_ninja_shuriken_bloody_bleeding");
Check(Lookup(katanaBb) == null && Lookup(katana) != null && Lookup(shurikenBb) != null,
    "live catalogue lacks the Bloody Bleeding katana and has the stock katana");

var remap = new ReplayCardRemap(Lookup);
int packets = 0, roundTrips = 0, unchangedRecords = 0, records = 0;
int missingGearIn = 0, missingGearOut = 0, missingEffectIn = 0, missingEffectOut = 0, killsIn = 0, killsOut = 0;
List<Key>? wolfirinGears = null;
using (var reader = new ReplayReader(args[1]))
{
    while (reader.Next() is { } record)
    {
        if (record.Kind is not (MatchRecorder.KindLoad or MatchRecorder.KindStream)) continue;
        records++;
        var output = remap.Rewrite(record.Data);
        if (ReferenceEquals(output, record.Data)) unchangedRecords++;
        var before = Parse(record.Data);
        var after = Parse(output);
        Check2(before.Count == after.Count, "rewrite keeps every packet in order");
        for (int i = 0; i < before.Count; i++)
        {
            var (service, message, body) = before[i];
            var (service2, message2, body2) = after[i];
            if (service != service2 || message != message2) throw new Exception("FAIL: packet header changed");
            if (service != 6 || message is not (10 or 11 or 67))
            {
                if (!body.SequenceEqual(body2)) throw new Exception("FAIL: unrelated packet changed");
                continue;
            }
            packets++;
            // Read then write must reproduce the recorded bytes, or rewriting would alter fields it does not touch.
            if (!RoundTrips(message, body)) throw new Exception($"FAIL: message {message} does not round-trip");
            roundTrips++;
            using var x = new BinaryReader(new MemoryStream(body));
            using var y = new BinaryReader(new MemoryStream(body2));
            if (message == 10)
            {
                x.ReadUInt32(); y.ReadUInt32();
                var a = UnitInit.ReadRecord(x); var b = UnitInit.ReadRecord(y);
                missingGearIn += a.Gears?.Count(g => Lookup(g) == null) ?? 0;
                missingGearOut += b.Gears?.Count(g => Lookup(g) == null) ?? 0;
                if (a.Key != b.Key || a.PlayerId != b.PlayerId || a.Team != b.Team || a.SkinKey != b.SkinKey ||
                    a.OwnerId != b.OwnerId || a.Controlled != b.Controlled)
                    throw new Exception("FAIL: unit create changed more than its gears");
                if (a.Gears?.Contains(katanaBb) == true) wolfirinGears = b.Gears;
            }
            else if (message == 11)
            {
                x.ReadUInt32(); y.ReadUInt32();
                var a = UnitUpdate.ReadRecord(x); var b = UnitUpdate.ReadRecord(y);
                missingEffectIn += a.Effects?.Keys.Count(k => Lookup(k) == null) ?? 0;
                missingEffectOut += b.Effects?.Keys.Count(k => Lookup(k) == null) ?? 0;
                if (a.Health != b.Health || a.Forcefield != b.Forcefield || a.Shield != b.Shield ||
                    a.Team != b.Team || a.Buffs?.Count != b.Buffs?.Count || a.Resource != b.Resource)
                    throw new Exception("FAIL: unit update changed more than effects and gear keys");
                if (a.Effects != null && b.Effects!.Count != a.Effects.Keys.Count(k => Lookup(k) != null))
                    throw new Exception("FAIL: an existing effect was dropped");
                if (b.CurrentGear is { } g && Lookup(g) == null) missingGearOut++;
                if (b.Ammo != null) missingGearOut += b.Ammo.Keys.Count(k => Lookup(k) == null);
            }
            else
            {
                var a = KillInfo.ReadRecord(x); var b = KillInfo.ReadRecord(y);
                if (a.DamageSource == katanaBb) killsIn++;
                if (b.DamageSource == katanaBb) killsOut++;
                if (a.DeadUnitId != b.DeadUnitId || a.Killer != b.Killer || a.Crit != b.Crit)
                    throw new Exception("FAIL: kill changed more than its damage source");
            }
        }
    }
}
Console.WriteLine($"records {records} ({unchangedRecords} passed through untouched), unit packets {packets}, rewritten {remap.RewrittenPackets}");
Check(roundTrips == packets && packets > 1000, $"all {packets} unit create/update/kill packets round-trip byte for byte");
Check(unchangedRecords > records * 9 / 10, "records without deleted cards are sent as the original bytes");
Check(missingGearIn > 0 && missingGearOut == 0, $"deleted gear keys: {missingGearIn} in recorded spawns, none sent");
Check(wolfirinGears != null && wolfirinGears.SequenceEqual([shuko, katana, shurikenBb]),
    "Wolfirin's Juan spawns with the stock katana in the Bloody Bleeding katana's slot, other gear unchanged");
Check(missingEffectIn > 0 && missingEffectOut == 0, $"deleted effects: {missingEffectIn} recorded, none sent");
Check(killsIn > 0 && killsOut == 0, $"{killsIn} katana kills keep a kill-feed icon");

// A hero whose stock gear is itself missing, or would duplicate a gear already held, is left alone.
var lonely = new ReplayCardRemap(key => key == katanaBb ? null : key == katana ? null : Lookup(key));
var frame = UnitCreateFrame(new UnitInit { Key = new Key("unit_hero_ninja"), Team = TeamType.Team1, PlayerId = 7, Gears = [shuko, katanaBb] });
Check(ReferenceEquals(lonely.Rewrite(frame), frame), "no substitute when the stock gear is also missing");
var duplicate = UnitCreateFrame(new UnitInit { Key = new Key("unit_hero_ninja"), Team = TeamType.Team1, PlayerId = 7, Gears = [shuko, katanaBb, katana] });
Check(ReferenceEquals(new ReplayCardRemap(Lookup).Rewrite(duplicate), duplicate), "no substitute that would duplicate a held gear");
Console.WriteLine("REPLAY_CARD_REMAP_OK checks=" + checks);

void Check2(bool ok, string label) { if (!ok) throw new Exception("FAIL: " + label); }

static List<(byte Service, byte Message, byte[] Body)> Parse(byte[] frames)
{
    var result = new List<(byte, byte, byte[])>();
    using var input = new BinaryReader(new MemoryStream(frames));
    while (input.BaseStream.Position < input.BaseStream.Length)
    {
        var length = input.Read7BitEncodedInt();
        var service = input.ReadByte(); var message = input.ReadByte();
        result.Add((service, message, input.ReadBytes(length - 2)));
    }
    return result;
}

static bool RoundTrips(byte message, byte[] body)
{
    using var input = new BinaryReader(new MemoryStream(body));
    using var output = new MemoryStream();
    using var writer = new BinaryWriter(output);
    if (message == 10) { writer.Write(input.ReadUInt32()); UnitInit.WriteRecord(writer, UnitInit.ReadRecord(input)); }
    else if (message == 11) { writer.Write(input.ReadUInt32()); UnitUpdate.WriteRecord(writer, UnitUpdate.ReadRecord(input)); }
    else KillInfo.WriteRecord(writer, KillInfo.ReadRecord(input));
    writer.Write(input.ReadBytes((int)(input.BaseStream.Length - input.BaseStream.Position)));
    writer.Flush();
    return output.ToArray().SequenceEqual(body);
}

static byte[] UnitCreateFrame(UnitInit unit)
{
    var writer = new BinaryWriter(new MemoryStream());
    writer.Write((byte)6); writer.Write((byte)10); writer.Write(4242u);
    UnitInit.WriteRecord(writer, unit);
    return RecordingSender.Frame(writer);
}
