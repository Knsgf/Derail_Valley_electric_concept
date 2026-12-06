// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using MPAPI;
using MPAPI.Interfaces;

namespace electric_sim.utilities;

// Optional Multiplayer mod integration. The host doesn't sync port or fuse changes made while it applies a client packet, so input handlers triggered then are deferred to the next physics frame.
internal static class multiplayer
{
    // Not in MPAPI yet, so read through reflection
    const string lifecycle_type_name = "Multiplayer.Components.Networking.NetworkLifecycle";

    private static readonly Queue<Action> _deferred_actions = [];

    private static bool        _initialised = false, _api_loaded = false;
    private static Func<bool>? _is_processing_packet;

    private static void initialise()
    {
        if (_initialised)
            return;
        _initialised = true;
        Assembly[] loaded_assemblies = AppDomain.CurrentDomain.GetAssemblies();
        _api_loaded = loaded_assemblies.Any(assembly => assembly.GetName().Name == "MultiplayerAPI");
        if (!_api_loaded)
            return;
        try
        {
            Type? lifecycle_type = loaded_assemblies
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
        Main.release_log($"Multiplayer integration: API {multiplayer_api.version()}, "
            + $"packet tracking {(_is_processing_packet != null ? "available" : "unavailable")}");
    }

    // Connected to a session hosted by somebody else, so the simulation must not run
    public static bool is_remote_client
    {
        get
        {
            initialise();
            return _api_loaded && multiplayer_api.is_remote_client();
        }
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

    // MPAPI types only resolve once the Multiplayer mod is known to be loaded
    private static class multiplayer_api
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string version() => MultiplayerAPI.LoadedApiVersion;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool is_remote_client()
        {
            IMultiplayerAPI? api = MultiplayerAPI.Instance;
            return api != null && api.IsConnected && !api.IsHost;
        }
    }
}
