// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using UnityEngine;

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
                car_spawn_handler.simulate_all_units();
                _system.simulate_all_substations_load();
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
