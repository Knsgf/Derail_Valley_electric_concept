// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using MPAPI;
using MPAPI.Interfaces;
using MPAPI.Interfaces.Packets;
using MPAPI.Types;

using electric_sim.utilities;

namespace electric_sim.multiplayer_integration;

// Host to clients: substations run on the host only, clients take over their state
public class substation_states_packet: IPacket
{
    public string[] locations { get; set; } = [];
    public float[]  voltages  { get; set; } = [];
    public float[]  loads     { get; set; } = [];
}

internal class session: multiplayer_session
{
    public string api_version => MultiplayerAPI.LoadedApiVersion;

    public bool is_remote_client
    {
        get
        {
            IMultiplayerAPI? api = MultiplayerAPI.Instance;
            return api != null && api.IsConnected && !api.IsHost;
        }
    }

    public bool is_host
    {
        get
        {
            IMultiplayerAPI? api = MultiplayerAPI.Instance;
            return api != null && api.IsConnected && api.IsHost && !api.IsSinglePlayer;
        }
    }

    public void send_substation_states(string[] locations, float[] voltages, float[] loads)
    {
        MultiplayerAPI.Server?.SendPacketToAll(
            new substation_states_packet { locations = locations, voltages = voltages, loads = loads },
            reliable: true, excludeSelf: true, excludePlayer: null);
    }
}

// Called through reflection by electric_sim's multiplayer shim
public static class bootstrap
{
    public static void initialise(string mod_id)
    {
        if (!MultiplayerAPI.IsMultiplayerLoaded)
            return;
        MultiplayerAPI.Instance.SetModCompatibility(mod_id, MultiplayerCompatibility.All);
        // A new client instance is created for every session, and packet handlers must be in place before it connects
        MultiplayerAPI.ClientStarted += register_client_packets;
        multiplayer.attach(new session());
    }

    private static void register_client_packets(IClient client)
    {
        client.RegisterPacket<substation_states_packet>(
            packet => multiplayer.receive_substation_states(packet.locations, packet.voltages, packet.loads));
    }
}
