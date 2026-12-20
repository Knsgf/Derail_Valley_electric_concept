// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Collections.Generic;

using LocoSim.Implementations;
using UnityEngine;

using electric_sim.devices;

using static electric_sim.utilities.sensor_grabber;
using static electric_sim.utilities.signal_cable;

namespace electric_sim.client;

internal class remote_unit: IDisposable
{
    private readonly pantograph _pantograph;
    private readonly Port       _state_signals;
    private readonly int        _pantograph_raised_signal, _sidepan_deployed_signal;

    private bool _disposed = false;

    public remote_unit(Dictionary<string, Fuse> fuses, Dictionary<string, Port> ports, TrainCar unit, bool is_unit_A)
    {
        Fuse appliances   = grab_fuse(fuses, "fusebox.ELECTRONICS_MAIN"    );
        Fuse control_air  = grab_fuse(fuses, "fusebox.CONTROL_AIR"         );
        Fuse main_breaker = grab_fuse(fuses, "[MainBreakerContacts].CLOSED");
        if (is_unit_A)
        {
            _state_signals            = grab_port(ports, "[internal_MU].CONTROL_AB1");
            _pantograph_raised_signal = (int) AB1_signals.unit_A_pantograph_raised;
            _sidepan_deployed_signal  = (int) AB1_signals.unit_A_sidepan_deployed;
        }
        else
        {
            _state_signals            = grab_port(ports, "[internal_MU].CONTROL_BA2");
            _pantograph_raised_signal = (int) BA2_signals.unit_B_pantograph_raised;
            _sidepan_deployed_signal  = (int) BA2_signals.unit_B_sidepan_deployed;
        }
        _pantograph = new(unit.gameObject, roof_bus: null, appliances, control_air, main_breaker, ports);
    }

    public void simulate()
    {
        if (_disposed)
            return;
        float state_signals = _state_signals.Value;
        _pantograph.simulate_visuals(Time.deltaTime,
            raised:           port_value_signal_active(state_signals, _pantograph_raised_signal),
            sidepan_deployed: port_value_signal_active(state_signals, _sidepan_deployed_signal )
        );
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _pantograph.Dispose();
        }
    }
}
