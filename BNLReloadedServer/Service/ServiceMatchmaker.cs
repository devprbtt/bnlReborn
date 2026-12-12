using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Logging;
using BNLReloadedServer.ServerTypes;

namespace BNLReloadedServer.Service;

public class ServiceMatchmaker(ISender sender) : IServiceMatchmaker
{
    private enum ServiceMatchmakerId : byte
    {
        MessageEnterQueue = 0,
        MessageLeaveQueue = 1,
        MessageEnableBackfilling = 2,
        MessageEnableNewHeroLeagueProtection = 3,
        MessageConfirmMatch = 4,
        MessageMatchmakerUpdate = 5,
        MessageQueueLeft = 6,
        MessageGetCustomGamesList = 7,
        MessageJoinCustomGame = 8,
        MessageSpectateCustomGame = 9,
        MessageCreateCustomGame = 10,
        MessageStartCustomGame = 11,
        MessageBackfillCustomGame = 12,
        MessageLeaveCustomGame = 13,
        MessageApplyCustomGameSettings = 14,
        MessageSwitchTeam = 15,
        MessageKickPlayer = 16,
        MessageStartTimeTrial = 17,
        MessageRestartTimeTrial = 18,
        MessageUpdateCustomGame = 19,
        MessageCustomGamePlayerKicked = 20,
        MessageExitCustomGame = 21,
        MessageRegisterCustomGame = 22,
        MessageJoinCustomGameBySteam = 23,
        MessageSetCustomGameThirdPerson = 24,
        MessageSetWaitingArenaEnabled = 25,
        MessageJoinWaitingArena = 26,
        MessageLeaveWaitingArena = 27,
        MessageWaitingArenaUpdate = 28,
        MessageChangeWaitingArenaHero = 29,
        MessageSetCustomGameRandomHeroes = 30,
        MessageSetCustomGameTeamCombat = 31,
        MessageSetCustomGameTeamOption = 32,
        MessageSetCustomTestDummies = 33,
        MessageSpawnCustomTestDummy = 34,
        MessageStartTimeTrialCourse = 35,
        MessageSetMapPreferences = 36,
        MessageSetCustomFillBots = 37
    }

    private readonly IRegionServerDatabase _serverDatabase = Databases.RegionServerDatabase;

    private void ReceiveSetMapPreferences(BinaryReader reader)
    {
        if (!MapPreferences.TryRead(reader, out byte mode, out var choices) || sender.AssociatedPlayerId is not { } player) return;
        var known = CatalogueHelper.GetCards<CardMap>(CardCategory.Map).Select(m => m.Key.Hash).ToHashSet();
        MapPreferences.Set(player, mode, choices, known);
    }

    private static BinaryWriter CreateWriter()
    {
        var memStream = new MemoryStream();
        var writer = new BinaryWriter(memStream);
        writer.Write((byte)ServiceId.ServiceMatchmaker);
        return writer;
    }

    private void ReceiveEnterQueue(BinaryReader reader)
    {
        var gameMode = Key.ReadRecord(reader);
        if (sender.AssociatedPlayerId.HasValue)
        {
            _serverDatabase.JoinQueue(sender.AssociatedPlayerId.Value, gameMode, this);
        }
    }

    private void ReceiveLeaveQueue(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
        {
            _serverDatabase.LeaveQueue(sender.AssociatedPlayerId.Value, this);
        }
    }

    private void ReceiveEnableBackfilling(BinaryReader reader)
    {
        var enable = reader.ReadBoolean();
        if (sender.AssociatedPlayerId.HasValue)
        {
            _serverDatabase.EnableBackfilling(sender.AssociatedPlayerId.Value, enable);
        }
    }

    private void ReceiveEnableNewHeroLeagueProtection(BinaryReader reader)
    {
        var enable = reader.ReadBoolean();
    }

    private void ReceiveConfirmMatch(BinaryReader reader)
    {
        var confirmMatch = reader.ReadBoolean();
        if (sender.AssociatedPlayerId.HasValue)
        {
            _serverDatabase.ConfirmMatch(sender.AssociatedPlayerId.Value, confirmMatch, this);
        }
    }

    public void SendMatchmakerUpdate(MatchmakerUpdate matchmakerUpdate)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageMatchmakerUpdate);
        MatchmakerUpdate.WriteRecord(writer, matchmakerUpdate);
        sender.Send(writer);
    }

    public void SendQueueLeft(uint actorId)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageQueueLeft);
        writer.Write(actorId);
        sender.Send(writer);
    }

    public void SendCustomGamesList(ushort rpcId, List<CustomGameInfo> customGamesList, string? error = null)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageGetCustomGamesList);
        writer.Write(rpcId);
        if (error == null)
        {
            writer.Write((byte)0);
            writer.WriteList(customGamesList, CustomGameInfo.WriteRecord);
        }
        else
        {
            writer.Write(byte.MaxValue);
            writer.Write(error);
        }
        sender.Send(writer);
    }

    private void ReceiveCustomGamesList(BinaryReader reader)
    {
        var rpcId = reader.ReadUInt16();
        SendCustomGamesList(rpcId, _serverDatabase.GetCustomGames());
    }

    public void SendJoinCustomGame(ushort rpcId, CustomGameJoinResult result, string? error = null)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageJoinCustomGame);
        writer.Write(rpcId);
        if (error == null)
        {
            writer.Write((byte)0);
            writer.WriteByteEnum(result);
        }
        else
        {
            writer.Write(byte.MaxValue);
            writer.Write(error);
        }
        sender.Send(writer);
    }

    private void ReceiveJoinCustomGame(BinaryReader reader)
    {
        var rpcId = reader.ReadUInt16();
        var gameId = reader.ReadUInt64();
        var password = reader.ReadString();
        if (!sender.AssociatedPlayerId.HasValue) return;
        var enterStatus = _serverDatabase.AddToCustomGame(sender.AssociatedPlayerId.Value, gameId, password);
        SendJoinCustomGame(rpcId, enterStatus);
        if (enterStatus != CustomGameJoinResult.Accepted) return;
        var update = _serverDatabase.GetFullCustomGameUpdate(sender.AssociatedPlayerId.Value);
        if (update != null)
            SendUpdateCustomGame(update);
    }

    public void SendSpectateCustomGame(ushort rpcId, CustomGameSpectateResult result, string? error = null)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageSpectateCustomGame);
        writer.Write(rpcId);
        if (error == null)
        {
            writer.Write((byte)0);
            writer.WriteByteEnum(result);
        }
        else
        {
            writer.Write(byte.MaxValue);
            writer.Write(error);
        }
        sender.Send(writer);
    }

    private void ReceiveSpectateCustomGame(BinaryReader reader)
    {
        var rpcId = reader.ReadUInt16();
        var gameId = reader.ReadUInt64();
        var password = reader.ReadString();
        if (!sender.AssociatedPlayerId.HasValue)
        {
            SendSpectateCustomGame(rpcId, CustomGameSpectateResult.NoSuchGame);
        }
        else
        {
            var res = _serverDatabase.CheckSpectateCustomGame(sender.AssociatedPlayerId.Value, gameId, password);
            SendSpectateCustomGame(rpcId, res);
            if (res is CustomGameSpectateResult.Accepted)
            {
                _serverDatabase.SpectateCustomGame(sender.AssociatedPlayerId.Value, gameId);
            }
        }
    }

    private void ReceiveCreateCustomGame(BinaryReader reader)
    {
        var gameName = reader.ReadString();
        var password = reader.ReadString();
        if (sender.AssociatedPlayerId == null) return;
        _serverDatabase.AddCustomGame(gameName, password, sender.AssociatedPlayerId.Value);
    }

    private void ReceiveStartCustomGame(BinaryReader reader)
    {
        var signedMap = reader.ReadOption(reader.ReadString);
        if (sender.AssociatedPlayerId == null) return;
        _serverDatabase.StartCustomGame(sender.AssociatedPlayerId.Value, signedMap);
    }

    private void ReceiveBackfillCustomGame(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId == null) return;
        _serverDatabase.BackfillCustomGame(sender.AssociatedPlayerId.Value);
    }

    private void ReceiveLeaveCustomGame(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
        {
            _serverDatabase.RemoveFromCustomGame(sender.AssociatedPlayerId.Value);
        }
    }

    private void ReceiveApplyCustomGameSettings(BinaryReader reader)
    {
        var customGameSettings = CustomGameSettings.ReadRecord(reader);
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.UpdateCustomSettings(sender.AssociatedPlayerId.Value, customGameSettings);
    }

    private void ReceiveSetCustomGameRandomHeroes(BinaryReader reader)
    {
        var enabled = reader.ReadBoolean();
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.UpdateCustomRandomHeroes(sender.AssociatedPlayerId.Value, enabled);
    }

    private void ReceiveSetCustomGameThirdPerson(BinaryReader reader)
    {
        var enabled = reader.ReadBoolean();
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.UpdateCustomThirdPerson(sender.AssociatedPlayerId.Value, enabled);
    }

    private void ReceiveSwitchTeam(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.SwitchTeam(sender.AssociatedPlayerId.Value);
    }

    private void ReceiveKickPlayer(BinaryReader reader)
    {
        var playerId = reader.ReadUInt32();
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.KickFromCustomGame(playerId, sender.AssociatedPlayerId.Value);
    }

    private void ReceiveStartTimeTrial(BinaryReader reader)
    {
        if (!sender.AssociatedPlayerId.HasValue) return;
        // The time trial menu never drops the queue the way the custom game and map editor buttons
        // do, and a pop landing mid-course would drag the player into a second match.
        _serverDatabase.LeaveQueue(sender.AssociatedPlayerId.Value, this);
        _serverDatabase.StartTimeTrialGame(sender.AssociatedPlayerId.Value);
    }

    private void ReceiveRestartTimeTrial(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.RestartTimeTrialGame(sender.AssociatedPlayerId.Value);
    }

    private void ReceiveStartTimeTrialCourse(BinaryReader reader)
    {
        var rpcId = reader.ReadUInt16();
        var map = Key.ReadRecord(reader);
        bool started = sender.AssociatedPlayerId is { } playerId && _serverDatabase.StartTimeTrialCourse(playerId, map, this);
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageStartTimeTrialCourse);
        writer.Write(rpcId);
        writer.Write((byte)0);
        writer.Write(started);
        sender.Send(writer);
    }

    public void SendUpdateCustomGame(CustomGameUpdate update)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageUpdateCustomGame);
        CustomGameUpdate.WriteRecord(writer, update);
        if (update.TeamCombat.HasValue)
        {
            writer.Write(0x54434D31u); // TCM1; older clients ignore the message tail.
            writer.Write(update.TeamCombat.Value);
            if (update.TeamKilling.HasValue && update.TeamSwitching.HasValue) {
                writer.Write(0x54434D32u); writer.Write(update.TeamKilling.Value); writer.Write(update.TeamSwitching.Value);
                if (update.TestDummies.HasValue)
                {
                    writer.Write(0x44554D31u); writer.Write(update.TestDummies.Value);
                    if (update.FillBots.HasValue)
                    {
                        writer.Write(0x424F5431u); writer.Write(update.FillBots.Value);
                        if (update.BotLimit is byte limit)
                        {
                            writer.Write(0x424F5432u); writer.Write(limit); writer.Write(update.BotCapacity);
                        }
                    }
                }
            }
        }
        sender.Send(writer);
    }

    public void SendCustomGamePlayerKicked(uint playerId)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageCustomGamePlayerKicked);
        writer.Write(playerId);
        sender.Send(writer);
    }

    public void SendExitCustomGame()
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageExitCustomGame);
        sender.Send(writer);
    }

    private void ReceiveRegisterCustomGame(BinaryReader reader)
    {
        var gameId = reader.ReadUInt64();
    }

    public void SendJoinCustomGameBySteam(ushort rpcId, CustomGameJoinResult result, string? error = null)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageJoinCustomGameBySteam);
        writer.Write(rpcId);
        if (error == null)
        {
            writer.Write((byte)0);
            writer.WriteByteEnum(result);
        }
        else
        {
            writer.Write(byte.MaxValue);
            writer.Write(error);
        }
        sender.Send(writer);
    }

    private void ReceiveJoinCustomGameBySteam(BinaryReader reader)
    {
        var rpcId = reader.ReadUInt16();
        var gameId = reader.ReadUInt64();
    }

    private void ReceiveSetWaitingArenaEnabled(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.SetWaitingArenaEnabled(sender.AssociatedPlayerId.Value, reader.ReadBoolean(), this);
    }

    private void ReceiveJoinWaitingArena(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.JoinWaitingArena(sender.AssociatedPlayerId.Value, this);
    }

    private void ReceiveLeaveWaitingArena(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.LeaveWaitingArena(sender.AssociatedPlayerId.Value, this);
    }

    private void ReceiveChangeWaitingArenaHero(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId.HasValue)
            _serverDatabase.ChangeWaitingArenaHero(sender.AssociatedPlayerId.Value);
    }

    public void SendWaitingArenaUpdate(bool enabled, bool inArena, int playersInQueue)
    {
        using var writer = CreateWriter();
        writer.Write((byte)ServiceMatchmakerId.MessageWaitingArenaUpdate);
        writer.Write(enabled);
        writer.Write(inArena);
        writer.Write(playersInQueue);
        sender.Send(writer);
    }

    public bool Receive(BinaryReader reader)
    {
        var serviceMatchmakerId = reader.ReadByte();
        ServiceMatchmakerId? matchEnum = null;
        if (Enum.IsDefined(typeof(ServiceMatchmakerId), serviceMatchmakerId))
        {
            matchEnum = (ServiceMatchmakerId)serviceMatchmakerId;
        }

        Log.Debug(LogCat.Net, $"ServiceMatchmakerId: {Log.EnumName(matchEnum, serviceMatchmakerId)}");

        switch (matchEnum)
        {
            case ServiceMatchmakerId.MessageEnterQueue:
                ReceiveEnterQueue(reader);
                break;
            case ServiceMatchmakerId.MessageLeaveQueue:
                ReceiveLeaveQueue(reader);
                break;
            case ServiceMatchmakerId.MessageEnableBackfilling:
                ReceiveEnableBackfilling(reader);
                break;
            case ServiceMatchmakerId.MessageEnableNewHeroLeagueProtection:
                ReceiveEnableNewHeroLeagueProtection(reader);
                break;
            case ServiceMatchmakerId.MessageConfirmMatch:
                ReceiveConfirmMatch(reader);
                break;
            case ServiceMatchmakerId.MessageGetCustomGamesList:
                ReceiveCustomGamesList(reader);
                break;
            case ServiceMatchmakerId.MessageJoinCustomGame:
                ReceiveJoinCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageSpectateCustomGame:
                ReceiveSpectateCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageCreateCustomGame:
                ReceiveCreateCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageStartCustomGame:
                ReceiveStartCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageBackfillCustomGame:
                ReceiveBackfillCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageLeaveCustomGame:
                ReceiveLeaveCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageApplyCustomGameSettings:
                ReceiveApplyCustomGameSettings(reader);
                break;
            case ServiceMatchmakerId.MessageSwitchTeam:
                ReceiveSwitchTeam(reader);
                break;
            case ServiceMatchmakerId.MessageKickPlayer:
                ReceiveKickPlayer(reader);
                break;
            case ServiceMatchmakerId.MessageStartTimeTrial:
                ReceiveStartTimeTrial(reader);
                break;
            case ServiceMatchmakerId.MessageRestartTimeTrial:
                ReceiveRestartTimeTrial(reader);
                break;
            case ServiceMatchmakerId.MessageStartTimeTrialCourse:
                ReceiveStartTimeTrialCourse(reader);
                break;
            case ServiceMatchmakerId.MessageSetMapPreferences:
                ReceiveSetMapPreferences(reader);
                break;
            case ServiceMatchmakerId.MessageRegisterCustomGame:
                ReceiveRegisterCustomGame(reader);
                break;
            case ServiceMatchmakerId.MessageJoinCustomGameBySteam:
                ReceiveJoinCustomGameBySteam(reader);
                break;
            case ServiceMatchmakerId.MessageSetCustomGameRandomHeroes:
                ReceiveSetCustomGameRandomHeroes(reader);
                break;
            case ServiceMatchmakerId.MessageSetCustomTestDummies:
                var dummiesEnabled = reader.ReadBoolean();
                if (sender.AssociatedPlayerId is { } ownerId) _serverDatabase.UpdateCustomTestDummies(ownerId, dummiesEnabled);
                break;
            case ServiceMatchmakerId.MessageSetCustomFillBots:
                var fillBots = reader.ReadBoolean();
                var botLimit = reader.BaseStream.Position < reader.BaseStream.Length ? reader.ReadByte() : (byte)10;
                if (sender.AssociatedPlayerId is { } fillOwnerId) _serverDatabase.UpdateCustomFillBots(fillOwnerId, fillBots, botLimit);
                break;
            case ServiceMatchmakerId.MessageSpawnCustomTestDummy:
                var dummyHealth = reader.ReadInt32();
                if (sender.AssociatedPlayerId is { } playerId && _serverDatabase.GetGameInstance(playerId) is GameInstance game)
                    game.SpawnCustomTestDummy(playerId, dummyHealth);
                break;
            case ServiceMatchmakerId.MessageSetCustomGameTeamOption:
                var switching = reader.ReadBoolean();
                var optionEnabled = reader.ReadBoolean();
                if (sender.AssociatedPlayerId.HasValue)
                    _serverDatabase.UpdateCustomTeamOption(sender.AssociatedPlayerId.Value, switching, optionEnabled);
                break;
            case ServiceMatchmakerId.MessageSetCustomGameTeamCombat:
                var enabled = reader.ReadBoolean();
                if (sender.AssociatedPlayerId.HasValue)
                    _serverDatabase.UpdateCustomTeamCombat(sender.AssociatedPlayerId.Value, enabled);
                break;
            case ServiceMatchmakerId.MessageSetCustomGameThirdPerson:
                ReceiveSetCustomGameThirdPerson(reader);
                break;
            case ServiceMatchmakerId.MessageSetWaitingArenaEnabled:
                ReceiveSetWaitingArenaEnabled(reader);
                break;
            case ServiceMatchmakerId.MessageJoinWaitingArena:
                ReceiveJoinWaitingArena(reader);
                break;
            case ServiceMatchmakerId.MessageLeaveWaitingArena:
                ReceiveLeaveWaitingArena(reader);
                break;
            case ServiceMatchmakerId.MessageChangeWaitingArenaHero:
                ReceiveChangeWaitingArenaHero(reader);
                break;
            default:
                Log.Warn(LogCat.Net, $"Unknown service matchmaker id {Log.EnumName(matchEnum, serviceMatchmakerId)}");
                return false;
        }

        return true;
    }
}
