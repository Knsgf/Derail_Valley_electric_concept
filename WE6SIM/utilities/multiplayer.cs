// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

using static UnityModManagerNet.UnityModManager;

namespace electric_sim.utilities;

// Implemented by electric_sim.Multiplayer.dll, the only assembly that references the Multiplayer API
internal interface multiplayer_session
{
    string api_version      { get; }
    bool   is_remote_client { get; }
    bool   is_host          { get; }
    void   send_substation_states(string[] locations, float[] voltages, float[] loads);
}

// Optional Multiplayer mod integration. The host doesn't sync port or fuse changes made while it applies a client packet, so input handlers triggered then are deferred to the next physics frame.
internal static class multiplayer
{
    const string multiplayer_mod_id  = "Multiplayer";
    const string integration_file    = "electric_sim.Multiplayer.dll";
    const string bootstrap_type_name = "electric_sim.multiplayer_integration.bootstrap";
    // Not in MPAPI yet, so read through reflection
    const string lifecycle_type_name = "Multiplayer.Components.Networking.NetworkLifecycle";

    private static readonly Queue<Action> _deferred_actions = [];

    private static multiplayer_session? _session;
    private static bool                 _initialised = false;
    private static Func<bool>?          _is_processing_packet;

    public static event Action<string[], float[], float[]>? substation_states_received;

    public static void set_up(ModEntry mod)
    {
        // Every mod is loaded by the first frame
        mod.OnLateUpdate += load_integration;
    }

    private static void load_integration(ModEntry mod, float delta_time)
    {
        mod.OnLateUpdate -= load_integration;
        if (FindMod(multiplayer_mod_id)?.Active != true)
            return;
        string integration_path = Path.Combine(mod.Path, integration_file);
        if (!File.Exists(integration_path))
        {
            Main.release_log($"{integration_file} not found, multiplayer support disabled");
            return;
        }
        try
        {
            Assembly.LoadFrom(integration_path)
                .GetType(bootstrap_type_name, throwOnError: true)
                .GetMethod("initialise", BindingFlags.Public | BindingFlags.Static)
                ?.Invoke(null, [mod.Info.Id]);
        }
        catch (Exception ex)
        {
            Main.release_log($"Multiplayer integration failed to load: {ex}");
        }
    }

    // Called by electric_sim.Multiplayer.dll
    internal static void attach(multiplayer_session session)
    {
        _session = session;
    }

    internal static void receive_substation_states(string[] locations, float[] voltages, float[] loads)
    {
        substation_states_received?.Invoke(locations, voltages, loads);
    }

    private static void initialise()
    {
        if (_initialised || _session == null)
            return;
        _initialised = true;
        try
        {
            Type? lifecycle_type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType(lifecycle_type_name, throwOnError: false))
                .FirstOrDefault(found_type => found_type != null);
            PropertyInfo? instance_property = lifecycle_type?.GetProperty("Instance",
                BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            PropertyInfo? processing_property = lifecycle_type?.GetProperty("IsProcessingPacket", BindingFlags.Public | BindingFlags.Instance);
            if (instance_property != null && processing_property != null)
            {
                ParameterExpression lifecycle = Expression.Variable(lifecycle_type!, "lifecycle");
                _is_processing_packet = Expression.Lambda<Func<bool>>(
                    Expression.Block(
                        [lifecycle],
                        Expression.Assign(lifecycle, Expression.Property(null, instance_property)),
                        Expression.Condition(
                            Expression.Equal(lifecycle, Expression.Constant(null, lifecycle_type!)),
                            Expression.Constant(false),
                            Expression.Property(lifecycle, processing_property)
                        )
                    )
                ).Compile();
            }
        }
        catch (Exception ex)
        {
            Main.release_log($"Multiplayer packet tracking unavailable: {ex.Message}");
            _is_processing_packet = null;
        }
        Main.release_log($"Multiplayer integration: API {_session.api_version}, "
            + $"packet tracking {(_is_processing_packet != null ? "available" : "unavailable")}");
    }

    // Connected to a session hosted by somebody else, so the simulation must not run
    public static bool is_remote_client
    {
        get
        {
            initialise();
            return _session != null && _session.is_remote_client;
        }
    }

    // Hosting a session with other players
    public static bool is_host => _session != null && _session.is_host;

    public static void send_substation_states(string[] locations, float[] voltages, float[] loads)
    {
        _session?.send_substation_states(locations, voltages, loads);
    }

    public static bool processing_packet
    {
        get
        {
            initialise();
            return _is_processing_packet != null && _is_processing_packet();
        }
    }

    public static void defer(Action action)
    {
        _deferred_actions.Enqueue(action);
    }

    public static void run_deferred_actions()
    {
        int pending_actions = _deferred_actions.Count;
        while (pending_actions-- > 0)
        {
            Action action = _deferred_actions.Dequeue();
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Main.release_log($"Deferred input handler failed: {ex}");
            }
        }
    }

    public static void clear_deferred_actions()
    {
        _deferred_actions.Clear();
    }
}
