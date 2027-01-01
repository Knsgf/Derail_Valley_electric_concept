// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using UnityEngine;

using DV.Simulation.Cars;

using LocoSim.Implementations;
using LocoSim.Implementations.Wheels;

using electric_sim.devices;
using electric_sim.unit_A;
using electric_sim.utilities;

using static electric_sim.devices.control_stand;
using static electric_sim.utilities.sensor_grabber;
using static electric_sim.utilities.signal_cable;

namespace electric_sim.unit_B;

internal class unit_B_sim: electric_device
{
    private readonly TrainCar       _unit;
    private readonly SimController  _simulation;
    
    private readonly pantograph                 _pantograph;
    private readonly roof_busbar                _roof_bus;
    private readonly camshaft_motor             _secondary_controller;
    private readonly battery_panel              _battery_cabinet;
    private readonly dummy_voltage_regulator    _traction_motor_temperature;
    private readonly PoweredWheelsManager       _driving_axles;
    private readonly control_stand              _control_stand;
    private readonly red_ditch_light_controller _red_light_controller;
    private readonly throttle_HUD               _HUD_notch_readout;

    private readonly Fuse _appliances, _main_breaker, _motor_breaker, _compressor_on, _control_air;
    private readonly Port _control_AB1, _control_BA1, _control_BA2;
    private readonly Port _total_load, _wheel_RPM, _traction_motor_RPM, _integrity, _traction_motor_heat, _idling_damage;
    private readonly Port _relative_voltage, _resistor_temperature, _resistor_damage;
    private readonly Port _blower_speed, _motor_cooling, _motor_current_temperature;
    private readonly Port _contactor_on_sound, _contactor_off_sound;
    private readonly Port _throttle_handle;

    private readonly Action<float> set_primary_notch, set_seconday_notch, set_reverse_current_lamp, set_transition_lamp;
    private readonly Action<float> set_independent_brake, set_sander;
    private readonly Action<float> throttle_relay, field_handle_relay, selector_relay;

    private int   _secondary_camshaft_target_notch = 1, _primary_camshaft_current_notch;
    private bool  _cab_active = false, _simulation_go = false,  _contactor_on_click = false, _contactor_off_click = false;
    private float _integrity_refresh_time = 0.0f, _AB1 = 0.0f;

    public unit_B_sim(Dictionary<string, Fuse> fuses, Dictionary<string, Port> ports, TrainCar unit)
        : base("unit_B_sim")
    {
        unit.brakeSystem.SetHandbrakePosition(1.0f, forced: true);  // Prevent spawned unit from rolling off when a player fast travels
        SimController? simulation = unit.SimController ?? throw new ArgumentNullException("No simulation component");

        _main_breaker  = grab_fuse(fuses, "[MainBreakerContacts].CLOSED"          );
        _motor_breaker = grab_fuse(fuses, "[MainBreakerContacts].MOTOR_POWER"     );
        _compressor_on = grab_fuse(fuses, "[MainBreakerContacts].COMPRESSOR_POWER");
        _control_air   = grab_fuse(fuses, "fusebox.CONTROL_AIR"                   );
        _appliances    = grab_fuse(fuses, "fusebox.ELECTRONICS_MAIN"              );
        set_up_fuses(_appliances);
        _main_breaker.StateUpdated  += main_breaker_trip_relay;
        _motor_breaker.StateUpdated += main_breaker_trip_relay;

        _control_AB1 = grab_port(ports, "[internal_MU].CONTROL_AB1");
        _control_BA1 = grab_port(ports, "[internal_MU].CONTROL_BA1");
        _control_BA2 = grab_port(ports, "[internal_MU].CONTROL_BA2");
        
        _total_load                = grab_port(ports, "[internal_MU].PANTOGRAPHS_LOAD"            );
        _wheel_RPM                 = grab_port(ports, "traction.WHEEL_RPM_EXT_IN"                 );
        _traction_motor_RPM        = grab_port(ports, "[CustomSimulation].MOTOR_RPM"              );
        _relative_voltage          = grab_port(ports, "[CustomSimulation].RELATIVE_SUPPLY_VOLTAGE");
        _traction_motor_heat       = grab_port(ports, "[CustomSimulation].MOTOR_HEAT_B"           );
        _integrity                 = grab_port(ports, "[CustomSimulation].MOTOR_INTEGRITY"        );
        _idling_damage             = grab_port(ports, "[CustomSimulation].IDLING_DAMAGE"          );
        _motor_current_temperature = grab_port(ports, "tmHeat.TEMPERATURE"                        );
        _blower_speed              = grab_port(ports, "[CustomSimulation].BLOWERS_RELATIVE_SPEED" );
        _motor_cooling             = grab_port(ports, "[CustomSimulation].MOTOR_COOLING_B"        );
        _resistor_temperature      = grab_port(ports, "[CustomGauges].RESISTORS_TEMPERATURE"      );
        _resistor_damage           = grab_port(ports, "[CustomSimulation].RESISTOR_DAMAGE"        );
        foreach (GameObject current_object in unit.gameObject.AllChildren())
        {
            PoweredWheelsManager? driving_axles = current_object.GetComponent<PoweredWheelsManager>();
            if (driving_axles is not null)
            {
                /*
                Main.log($"PoweredWheelsManager {driving_axles.poweredWheels.Length}");
                foreach (PoweredWheel? axle in driving_axles.poweredWheels)
                {
                    if (axle is not null)
                        Main.log($"{axle.index} {axle.state}");
                }
                */
                _driving_axles = driving_axles;
                break;
            }
        }
        if (_driving_axles is null)
            throw new Exception("No powered wheels manager");
        assert.condition(_driving_axles.poweredWheels.Length == 3);
        _driving_axles.PoweredWheelKilled    += motor_cut_out;
        _driving_axles.PoweredWheelSetOnFire += motor_cut_out;
        _driving_axles.PoweredWheelRepaired  += motor_cut_in;
        refresh_motor_status();

        _contactor_on_sound  = grab_port(ports, "[CustomSimulation].CONTACTOR_ON" );
        _contactor_off_sound = grab_port(ports, "[CustomSimulation].CONTACTOR_OFF");

        _secondary_controller = new camshaft_motor(unit_A_sim.camshaft_notches, _appliances, drop_to_1_on_power_loss: false);

        _battery_cabinet             = new(fuses, ports, unit.brakeSystem);
        _roof_bus                    = new(ports, is_unit_A: false);
        _pantograph                  = new(unit.gameObject, _roof_bus, _appliances, _control_air, _main_breaker, ports);
        _traction_motor_temperature  = new(ports);
        _pantograph.toggled         += pantographs_status;
        _pantograph.sidepan_toggled += pantographs_status;
        
        _red_light_controller = new(_appliances, ports);
        _control_stand        = new(_appliances, ports);
        _control_stand.register_handler(     "brake_cutout",                cab_activation, needs_power: false);
        _control_stand.register_handler("independent_brake", synchronise_independent_brake, needs_power: false, default_setting: 1.0f);
        _control_stand.register_handler(           "sander",            synchronise_sander, needs_power: false);

        throttle_relay     = handle_relay(BA1_signals.throttle, BA1_shift.throttle, control_stand.throttle_notches    );
        field_handle_relay = handle_relay(BA1_signals.field   , BA1_shift.field   , control_stand.field_handle_notches);
        selector_relay     = handle_relay(BA1_signals.selector, BA1_shift.selector, control_stand.selector_notches    );
        _control_stand.register_handler("reverser_handle",     reverser_relay, default_setting: 0.5f);
        _control_stand.register_handler("throttle_handle",     throttle_relay);
        _control_stand.register_handler(   "field_handle", field_handle_relay);
        _control_stand.register_handler("selector_handle",     selector_relay, default_setting: (float) selector_modes.yard_power / selector_last_notch);
        _throttle_handle = grab_port(ports, "[Throttle].EXT_IN"        );

        _control_stand.register_handler("front_pantograph_switch", switch_relay(BA2_signals.front_pantograph));
        _control_stand.register_handler( "back_pantograph_switch", switch_relay(BA2_signals.back_pantograph ));
        _control_stand.register_handler(    "left_sidepan_switch", switch_relay(BA2_signals.left_sidepan    ));
        _control_stand.register_handler(   "right_sidepan_switch", switch_relay(BA2_signals.right_sidepan   ));
        _control_stand.register_handler( "main_breaker_on_button", enable_main_breaker);
        _control_stand.register_handler("main_breaker_off_button", (float button_port) 
            => toggle_port_signal(_control_BA1, (int) BA1_signals.breaker_trip, button_port >= 0.5f), needs_power: false);
        _control_stand.register_handler(   "fast_notching_switch", switch_relay(BA2_signals.fast_notching));
        _control_stand.register_handler(    "blower_speed_switch", switch_relay(BA2_signals.blower_mode  ));

        set_independent_brake = _control_stand.create_setter("independent_brake");
        set_sander            = _control_stand.create_setter(           "sander");

        _control_stand.register_handler("supply_volts", (float voltage) => _relative_voltage.Value = voltage / 1500.0f, needs_power: false);
        set_primary_notch  = _control_stand.create_wraparound_setter(  "primary_notch_hand", 1, unit_A_sim.camshaft_notches, 10.0f, 350.0f, unit_A_sim.gauge_delay);
        set_seconday_notch = _control_stand.create_wraparound_setter("secondary_notch_hand", 1, unit_A_sim.camshaft_notches, 10.0f, 350.0f, unit_A_sim.gauge_delay);
        _HUD_notch_readout = new(_control_stand.create_setter("throttle_HUD_readout"));
        _secondary_controller.notch_changed += signal_secondary_camshaft_notch;

        set_reverse_current_lamp = _control_stand.create_setter("reverse_current_lamp");
        set_transition_lamp      = _control_stand.create_setter(     "transition_lamp");
        
        _unit       = unit;
        _simulation = simulation;
        _control_AB1.ValueUpdatedInternally += MU_AB1_control;
        simulation.SimulationFlow.TickEvent += update_gauges_and_external_ports;
        publish_pantograph_state();
    }

    private void pantographs_status()
    {
        toggle_port_signal(_control_BA1, (int) BA1_signals.pantograph_up, !_pantograph.stowed || !_pantograph.sidepan_stowed);
        publish_pantograph_state();
    }

    // Clients animate pantographs from these bits
    private void publish_pantograph_state()
    {
        bool pantograph_raised = !_pantograph.stowed, sidepan_deployed = !_pantograph.sidepan_stowed;
        if (port_value_signal_active(_control_BA2.Value, (int) BA2_signals.unit_B_pantograph_raised) != pantograph_raised)
            toggle_port_signal(_control_BA2, (int) BA2_signals.unit_B_pantograph_raised, pantograph_raised);
        if (port_value_signal_active(_control_BA2.Value, (int) BA2_signals.unit_B_sidepan_deployed) != sidepan_deployed)
            toggle_port_signal(_control_BA2, (int) BA2_signals.unit_B_sidepan_deployed, sidepan_deployed);
    }

    private void synchronise_independent_brake(float raw_handle_position)
    {
        set_port_signal(_control_BA1, (int) BA1_signals.independent_brake, (int) BA1_shift.independent_brake, 
            Mathf.RoundToInt(raw_handle_position * control_stand.independent_brake_last_notch));
    }
    
    private void synchronise_sander(float sander_switch)
    {
        toggle_port_signal(_control_BA1, (int) BA1_signals.sander, sander_switch >= 0.5f);
    }

    private void reverser_relay(float raw_reverser)
    {
        Main.log($"RevB {raw_reverser}");
        set_port_signal(_control_BA1, (int) BA1_signals.reverser, (int) BA1_shift.reverser, Mathf.RoundToInt(raw_reverser * 2.0f));
    }

    private Action<float> handle_relay(BA1_signals signal, BA1_shift signal_shift, int notches)
    {
        float multiplier = notches - 1.0f;
        return delegate (float port_value)
        {
            set_port_signal(_control_BA1, (int) signal, (int) signal_shift, Mathf.RoundToInt(port_value * multiplier));
        };
    }

    private Action<float> switch_relay(BA2_signals signal)
    {
        return delegate (float port_value)
        {
            toggle_port_signal(_control_BA2, (int) signal, port_value >= 0.5f && _cab_active);
        };
    }

    private void enable_main_breaker(float button_port)
    {
        toggle_port_signal(_control_BA1, (int) BA1_signals.breaker_engage, 
            button_port >= 0.5f && _cab_active && _throttle_handle.Value < 1.0f / control_stand.throttle_notches);
    }

    private async void main_breaker_trip_relay(bool remain_on)
    {
        if (multiplayer.processing_packet)
        {
            multiplayer.defer(() => main_breaker_trip_relay(remain_on));
            return;
        }
        Main.log($"TRS {remain_on} {_main_breaker.State} {_motor_breaker.State}");
        log_stack.print();
        if (remain_on || port_value_signal_active(_control_AB1.Value, (int) BA1_signals.breaker_trip))
            return;
        toggle_port_signal(_control_BA1, (int) BA1_signals.breaker_trip, true);
        do
            await Task.Delay(500);
        while (_total_load.Value >= 10.0f);
        toggle_port_signal(_control_BA1, (int) BA1_signals.breaker_trip, false);
    }

    private void motor_cut_out(PoweredWheel axle)
    {
        assert.condition(axle.index is >= 0 and < 3);
        toggle_port_signal(_control_BA2, 1 << ((int) BA2_shift.unit_B_active_motors + axle.index), false);
    }

    private void motor_cut_in(PoweredWheel axle)
    {
        assert.condition(axle.index is >= 0 and < 3);
        toggle_port_signal(_control_BA2, 1 << ((int) BA2_shift.unit_B_active_motors + axle.index), true);
    }

    private void refresh_motor_status()
    {
        int motor_status = 1 << ((int) BA2_shift.unit_B_active_motors);
        for (int axle = 0; axle < 3; ++axle)
        {
            toggle_port_signal(_control_BA2, motor_status, _driving_axles.poweredWheels[axle].IsPowered);
            motor_status <<= 1;
        }
    }

    private void cab_activation(float valve)
    {
        if (valve < 0.5f)
            _cab_active = false;
        else if (!_cab_active)
        {
            _cab_active = true;
            throttle_relay    (0.0f);
            field_handle_relay(0.0f);
            //reverser_relay(_reverser_handle.Value);
            selector_relay((float) control_stand.selector_modes.yard_power / control_stand.selector_last_notch);
        }
    }

    private void signal_secondary_camshaft_notch(int current_notch)
    {
        set_seconday_notch(_secondary_controller.current_position);
        set_port_signal(_control_BA1, (int) BA1_signals.unit_B_camshaft_notch, (int) BA1_shift.unit_B_camshaft_notch,
            _secondary_controller.current_notch);
    }

    private void MU_AB1_control(float AB1)
    {
        if (disposed)
            return;
        
        _AB1 = AB1;     // Ensure up-to-date value when recursive calls are generated via port/fuse events
        _pantograph.toggle        (!port_value_signal_active(_AB1, (int) AB1_signals.unit_B_pantograph));
        _pantograph.sidepan_toggle(!port_value_signal_active(_AB1, (int) AB1_signals.unit_B_sidepan   ));
        
        _main_breaker.ChangeState (port_value_signal_active(_AB1, (int) AB1_signals.main_breaker    ));
        _motor_breaker.ChangeState(port_value_signal_active(_AB1, (int) AB1_signals.motor_breaker   ));
        _compressor_on.ChangeState(port_value_signal_active(_AB1, (int) AB1_signals.compressor_power));

        set_independent_brake(extract_signal_from_port_value(_AB1, (int) AB1_signals.independent_brake, 
            (int) AB1_shift.independent_brake) / independent_brake_last_notch);
        set_sander(port_value_signal_active(_AB1, (int) AB1_signals.sander) ? 1.0f : 0.0f);

        _secondary_camshaft_target_notch = extract_signal_from_port_value(_AB1, (int) AB1_signals.unit_B_camshaft_notch, 
            (int) AB1_shift.unit_B_camshaft_notch);
        switch (_secondary_camshaft_target_notch)
        {
            case 0:
                break;

            case unit_A_sim.roll_over_to_1:
                _secondary_controller.roll_over_move(to_1: true);
                break;

            case unit_A_sim.roll_over_to_full:
                _secondary_controller.roll_over_move(to_1: false);
                break;

            default:
                assert.condition(_secondary_camshaft_target_notch >= 1 && _secondary_camshaft_target_notch <= unit_A_sim.camshaft_notches);
                _secondary_controller.target_notch = _secondary_camshaft_target_notch;
                break;
        }

        _primary_camshaft_current_notch = extract_signal_from_port_value(_AB1, (int) AB1_signals.unit_A_camshaft_notch, 
            (int) AB1_shift.unit_A_camshaft_notch);
        _contactor_on_click  |= port_value_signal_active(_AB1, (int) AB1_signals.contactor_on );
        _contactor_off_click |= port_value_signal_active(_AB1, (int) AB1_signals.contactor_off);
    }

    public void simulate()
    {
        check_if_disposed();
        if (!_simulation_go)
            return;

        _motor_cooling.Value = _blower_speed.Value * (blower_controller.ambient_temperature_C 
            - _motor_current_temperature.Value) * blower_controller.full_motor_cooling_power_at_1C;
        resistor_heat.simulate_overheat_damage(Time.deltaTime, damage_per_frame: _resistor_damage, resistor_temperature: _resistor_temperature.Value);
        _pantograph.simulate(Time.deltaTime, _total_load.Value);

        _integrity_refresh_time -= Time.deltaTime;
        if (_integrity_refresh_time <= 0.0f)
        {
            _integrity_refresh_time = 10.0f;
            set_port_signal(_control_BA2, (int) BA2_signals.motor_integrity, (int) BA2_shift.motor_integrity, 
                Mathf.RoundToInt(Mathf.Clamp01(_integrity.Value) * 4095.0f));
            refresh_motor_status();
        }
    }

    private void update_gauges_and_external_ports()
    {
        _simulation_go = true;

        _contactor_on_sound.Value  =  _contactor_on_click ? 1.0f : 0.0f;
        _contactor_off_sound.Value = _contactor_off_click ? 1.0f : 0.0f;
        _contactor_on_click        = _contactor_off_click = false;
        set_primary_notch(_primary_camshaft_current_notch);
        float secondary_position = _secondary_controller.current_position;
        set_seconday_notch(secondary_position);
        _HUD_notch_readout.update(_primary_camshaft_current_notch, Mathf.RoundToInt(secondary_position));
        set_reverse_current_lamp(port_value_signal_active(_AB1, (int) AB1_signals.reverse_current) ? 1.0f : 0.0f);
        set_transition_lamp     (port_value_signal_active(_AB1, (int) AB1_signals.transition     ) ? 0.5f : 0.0f);
        _pantograph.update_external_ports();
        _traction_motor_RPM.Value = _wheel_RPM.Value * traction_motor.gear_ratio;
        _traction_motor_temperature.simulate(_traction_motor_heat.Value, _traction_motor_RPM.Value);
    }

    public override void Dispose()
    {
        if (!disposed)
        { 
            base.Dispose();
            _secondary_controller.Dispose();
            _pantograph.Dispose();
            _roof_bus.Dispose();
            _battery_cabinet.Dispose();
            _control_stand.Dispose();
            _red_light_controller.Dispose();
            _simulation.SimulationFlow.TickEvent -= update_gauges_and_external_ports;
            _control_AB1.ValueUpdatedInternally  -= MU_AB1_control;
            _main_breaker.StateUpdated           -= main_breaker_trip_relay;
            _motor_breaker.StateUpdated          -= main_breaker_trip_relay;
            _driving_axles.PoweredWheelKilled    -= motor_cut_out;
            _driving_axles.PoweredWheelSetOnFire -= motor_cut_out;
            _driving_axles.PoweredWheelRepaired  -= motor_cut_in;
        }
    }
}
