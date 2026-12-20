// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Linq;

using UnityEngine;

using electric_sim.utilities;

namespace electric_sim.catenary;

// Multiplayer: substations run on the host only. Clients receive their voltage and load, so that pantographs
// of any vehicle on a client read the same contact voltage as on the host.
public partial class overhead_equipment
{
    const float voltage_sync_threshold = 1.0f, load_sync_threshold = 10.0f;
    const float minimum_sync_interval  = 0.1f;
    const float maximum_sync_interval  = 2.0f;   // Also brings players who joined since up to date

    private string[]? _synced_locations;
    private float[]?  _synced_voltages, _synced_loads;
    private float     _time_since_sync = 0.0f;

    private void publish_substation_states()
    {
        _time_since_sync += Time.fixedDeltaTime;
        if (_time_since_sync < minimum_sync_interval || _all_substations == null || !multiplayer.is_host)
            return;
        if (_synced_locations == null || _synced_voltages == null || _synced_loads == null)
        {
            _synced_locations = [.. _all_substations.Select(current_substation => current_substation.map_location)];
            _synced_voltages  = new float[_all_substations.Length];
            _synced_loads     = new float[_all_substations.Length];
        }

        bool changed = _time_since_sync >= maximum_sync_interval;
        for (int index = 0; !changed && index < _all_substations.Length; ++index)
        {
            changed = Mathf.Abs(_all_substations[index].voltage - _synced_voltages[index]) > voltage_sync_threshold
                   || Mathf.Abs(_all_substations[index].load    - _synced_loads   [index]) > load_sync_threshold;
        }
        if (!changed)
            return;
        for (int index = 0; index < _all_substations.Length; ++index)
        {
            _synced_voltages[index] = _all_substations[index].voltage;
            _synced_loads   [index] = _all_substations[index].load;
        }
        multiplayer.send_substation_states(_synced_locations, _synced_voltages, _synced_loads);
        _time_since_sync = 0.0f;
    }

    private static void apply_substation_states(string[] locations, float[] voltages, float[] loads)
    {
        if (_system?._all_substations == null || _system._substation_indices == null)
            return;
        int received_substations = Math.Min(locations.Length, Math.Min(voltages.Length, loads.Length));
        for (int index = 0; index < received_substations; ++index)
        {
            if (_system._substation_indices.TryGetValue(locations[index], out int substation_index))
                _system._all_substations[substation_index].apply_remote_state(voltages[index], loads[index]);
        }
    }
}
