using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;

// Loads the Cinder Vale payload and its prepared CDB card through the server's own
// code paths: catalogue replication, MapDatabase, MapBinary decoding with stability
// initialization, the client map snapshot, the MapData wire record and cube counting.
// Run from the server repository root:
//   dotnet run --project tests/BNLReloadedServer.CinderValeMapFixture -- <public-catalogue.json>
if (args.Length != 1) throw new Exception("Pass the path to a public JSON card catalogue; run from server repository root.");
const string mapId = "map_sr2_cinder_vale";
var cardPath = Path.Combine("catalogue", "map-cinder-vale-20261224", mapId + ".card.json");

using var catalogue = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var cards = catalogue.RootElement.EnumerateArray()
    .Where(c => c.TryGetProperty("category", out _))
    .Where(c => c.GetProperty("_id").GetString() != mapId)
    .Select(c => JsonSerializer.Deserialize<Card>(c.GetRawText(), JsonHelper.DefaultSerializerSettings)!).ToList();
var newCard = JsonSerializer.Deserialize<Card>(File.ReadAllText(cardPath), JsonHelper.DefaultSerializerSettings)!;
cards.Add(newCard);
((ServerCatalogue)Databases.Catalogue).Replicate(cards);

int checks = 0;
void Check(bool value, string message) { checks++; if (!value) throw new Exception("FAIL " + message); }

var key = new Key(mapId);
var mapCard = key.GetCard<CardMap>();
Check(mapCard != null, "prepared card replicates as a CardMap");
Check(mapCard!.Name?.Text == "Cinder Vale" && mapCard.Image!.StartsWith("https://blocknload.cc/images/maps/"),
    "card name and hosted preview image");

var maps = new MapDatabase();
Check(maps.HasMap(key), "MapDatabase finds Maps/" + mapId + ".bnlbin");
var data = maps.LoadMapData(key);
Check(data != null, "payload deserializes through MapDatabase.LoadMapData");
Check(data!.Match == BNLReloadedServer.BaseTypes.MatchType.ShieldRush2, "match type is shield_rush_2");
Check(maps.GetCubeCount(key) == 2, "CasualMapPool counts two objectives per team");
Check(CasualMapPool.CountCubes(data, k => k.GetCard<CardUnit>()) == 2, "cube count from unit cards");

// The release card carries the objective roster for the client's cube picker.
var metadataPath = Path.Combine("catalogue", "map-cinder-vale-20261224", "release-metadata.json");
using var releaseMetadata = JsonDocument.Parse(File.ReadAllBytes(metadataPath));
var cardData = JsonSerializer.Deserialize<MapData>(
    releaseMetadata.RootElement.GetProperty("catalogue_map_data").GetRawText(), JsonHelper.DefaultSerializerSettings)!;
Check(cardData.BlocksData == null && cardData.Match == data.Match, "picker metadata preserves the mode without embedding geometry");
mapCard.Data = cardData;
using var cardBuffer = new MemoryStream();
using var cardWriter = new BinaryWriter(cardBuffer, System.Text.Encoding.UTF8, leaveOpen: true);
CardMap.WriteRecord(cardWriter, mapCard);
cardWriter.Flush();
cardBuffer.Position = 0;
using var cardReader = new BinaryReader(cardBuffer);
var replicated = CardMap.ReadRecord(cardReader);
Check(replicated.Data?.Units.Count == 4 &&
    CasualMapPool.CountCubes(replicated.Data, k => k.GetCard<CardUnit>()) == 2,
    "replicated map card gives the client two objectives while match geometry still loads from Maps");

// Every unit resolves to a catalogue card with the expected role.
foreach (var unit in data.Units)
    Check(unit.UnitKey.GetCard<CardUnit>() != null, "unit card exists: " + unit.UnitKey);
foreach (var team in new[] { TeamType.Team1, TeamType.Team2 })
{
    var own = data.Units.Where(u => u.Team == team).Select(u => u.UnitKey.GetCard<CardUnit>()!).ToList();
    Check(own.Count(c => c.IsBase) == 1 && own.Count(c => c.IsLine1) == 1 && !own.Any(c => c.IsLine2 || c.IsLine3),
        team + " has one base and one line-1 cube");
    Check(data.SpawnPoints.Count(s => s.Team == team) == 1, team + " has a spawn point");
}

// Runtime decoder with stability initialization, then the snapshot sent to clients.
var updater = new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => false);
var runtime = new MapBinary(data.Schema, data.BlocksData!, data.Size, data.Properties!.PlanePosition, updater);
var snapshot = new MapBinary(runtime.ToBinary(), data.Properties.PlanePosition, updater);
int solid = 0, locked = 0, fields = 0;
for (int x = 0; x < runtime.SizeX; x++)
for (int y = 0; y < runtime.SizeY; y++)
for (int z = 0; z < runtime.SizeZ; z++)
{
    var cell = runtime[x, y, z];
    Check(cell.Equals(snapshot[x, y, z]), $"client snapshot keeps cell {x},{y},{z}");
    Check(cell.Card != null, $"block card exists for id {cell.Id}");
    if (cell.IsSolid) solid++;
    if (y < 3 && !cell.IsAir) Check(cell.Id == 46, $"bottom three layers are granite at {x},{y},{z}");
    if (cell.IsLocked)
    {
        Check(cell.IsPassable && !cell.IsReplaceable && !cell.IsSolid, "spawn fill is passable no-build");
        locked++;
    }
    if (cell.Id == 44)
    {
        Check(cell.Team == (x < runtime.SizeX / 2 ? TeamType.Team1 : TeamType.Team2), "force field owned by its side");
        fields++;
    }
}
Check(locked == 512 && fields == 60, $"two spawn rooms: {locked} locked cells, {fields} force-field cells");

// Objectives stand on standard indestructible floating metal.
foreach (var unit in data.Units)
{
    var card = unit.UnitKey.GetCard<CardUnit>()!;
    if (!(card.IsBase || card.IsLine1 || card.IsLine2)) continue;
    int size = card.Size!.Value.x;
    for (int x = (int)unit.Position.X; x < unit.Position.X + size; x++)
    for (int z = (int)unit.Position.Z; z < unit.Position.Z + size; z++)
    {
        var below = runtime[x, (int)unit.Position.Y - 1, z];
        Check(below.Id == 10 && below.IsSolid && !below.Card.Destructible && below.Card.CanFloat,
            unit.UnitKey + " foundation is metal");
        Check(runtime[x, (int)unit.Position.Y, z].IsAir, unit.UnitKey + " footprint is clear");
    }
}

// Each Blockbuster marker is centred over its own 3x3 metal pad on the centre line.
var pads = data.Units.Where(u => u.UnitKey.GetCard<CardUnit>()!.Labels?.Contains(UnitLabel.DropPointBlockbuster) == true).ToList();
Check(pads.Count == 3, "three Blockbuster drop points");
foreach (var pad in pads)
{
    Check(pad.Position.X == runtime.SizeX / 2f, "pad is on the centre line");
    for (int dx = -1; dx <= 1; dx++)
    for (int dz = -1; dz <= 1; dz++)
        Check(runtime[(int)pad.Position.X + dx, (int)pad.Position.Y - 1, (int)pad.Position.Z + dz].Id == 10, "pad is 3x3 metal");
}

// The granite's top face (y 3) stands two blocks above the lava, and touching the lava kills.
Check(data.Properties.Plane == "LavaPlane" && data.Properties.KillPosition == data.Properties.PlanePosition
      && 3f - data.Properties.PlanePosition == 2f, "granite rises two blocks above a lethal lava plane");

// Spawn points sit inside the locked rooms.
foreach (var spawn in data.SpawnPoints)
    Check(runtime[(int)spawn.Position.X, (int)spawn.Position.Y, (int)spawn.Position.Z].IsLocked,
        spawn.Team + " spawn point is inside its no-build room");

// MapData wire record (sent with the zone) round-trips.
using (var stream = new MemoryStream())
{
    var writer = new BinaryWriter(stream);
    data.Write(writer);
    writer.Flush();
    stream.Position = 0;
    var copy = MapData.ReadRecord(new BinaryReader(stream));
    Check(copy.Units.Count == data.Units.Count && copy.SpawnPoints.Count == data.SpawnPoints.Count &&
          copy.Size.Equals(data.Size) && copy.BlocksData!.SequenceEqual(data.BlocksData!),
        "MapData wire record round-trips");
}

Console.WriteLine($"PASS {checks} checks; {solid} solid blocks, {locked} spawn no-build cells, {fields} force-field cells.");
