// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using UnityEngine;
using electric_sim.utilities;

namespace electric_sim.catenary;

public partial class overhead_equipment
{
    private class OCS_ticker: MonoBehaviour
    {
        private bool _track_player_movement = false;
        
        void Update()
        {
            if (_system == null)
                return;
            if (_track_player_movement)
            {
                Transform? player_view = PlayerManager.ActiveCamera?.transform;
                if (player_view is null)
                {
                    player_view = PlayerManager.PlayerTransform;
                    if (player_view is null)
                        return;
                }
                //(int x, int z) = world_position.get_absolute_position(player_view.position);
                //Main.log($"x={x} z={z}");
                _system.handle_scenery_visibility(player_view.position);
            }
        }

        void FixedUpdate()
        {
            if (_system != null)
            {
                multiplayer.run_deferred_actions();
                car_spawn_handler.simulate_all_units();
                if (!multiplayer.is_remote_client)
                {
                    _system.simulate_all_substations_load();
                    _system.publish_substation_states();
                }
            }
        }

#if DEBUG
        void OnGUI()
        {
            GUI.Box(new Rect(10, 10, 200, 30), $"{highest_substation_load:F1} A");
        }
#endif

        public void suspend_tracker()
        {
            _track_player_movement = false;
        }

        public void resume_tracker()
        {
            _track_player_movement = true;
        }
    }
}
