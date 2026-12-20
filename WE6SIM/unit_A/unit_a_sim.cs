// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

#if DEBUG
//#define CURRENT_TELEMETRY
//#define VOLTAGE_TELEMETRY
#else
#error Not for public release
#endif

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

using UnityEngine;

using DV.Simulation.Cars;
using LocoSim.Implementations;

using electric_sim.circuit_sim;
using electric_sim.devices;
using electric_sim.unit_B;
using electric_sim.utilities;

using static electric_sim.circuit_sim.circuit;
using static electric_sim.devices.control_stand;
using static electric_sim.utilities.sensor_grabber;
using static electric_sim.utilities.signal_cable;

namespace electric_sim.unit_A;

internal partial class unit_A_sim: electric_device
{
#if CURRENT_TELEMETRY
    const float minimum_current = -1.0f, minimum_log_current = 100.0f;
#endif
    
    public const int motors = 6;

    public const float motor_hitpoints        = 2000.0f, maximum_idling_damage  = 0.1f * motor_hitpoints;
    public const float maximum_idling_current =  800.0f, minimum_idling_current = 250.0f;
    public const float gauge_delay            = 0.2f;

    private readonly Dictionary<string, branch_user> _named_branches, _contactor_locations;
    private readonly Dictionary<string,       float> _element_resistances = [];

    private readonly Fuse _appliances, _control_air, _main_breaker_closed, _compressor_on, _motor_breaker;
    private readonly Port _torque_A, _wheel_RPM, _traction_motor_load, _traction_motor_RPM, _traction_motor_EMF, _jog_volts;
    private readonly Port _contactor_on_sound, _contactor_off_sound;
    private readonly Port _relative_voltage, _compressor_power, _traction_motor_heat_B, _integrity, _idling_damage;

    private readonly Port _control_AB1, _control_BA1, _control_BA2, _torque_B, _wheel_RPM_B, _traction_motor_load_B;

    private readonly SimController         _simulation;
    private readonly circuit               _circuit;
    private readonly resistor_heat         _resistor_grid;
    private readonly field_inductor_shunts _inductor_shunts;

    private readonly pantograph                 _pantograph;
    private readonly roof_busbar                _roof_bus;
    private readonly main_circuit_breaker       _main_breaker;
    private readonly traction_motor[]           _traction_motors;
    private readonly exciter                    _regenerative_field;
    private readonly blower_controller          _blowers;
    private readonly throttle_controller        _throttle_controller;
    private readonly control_stand              _control_stand;
    private readonly red_ditch_light_controller _red_light_controller;
    private readonly dummy_voltage_regulator    _traction_motor_temperature;
    private readonly electricity_meter          _meter;
    private readonly throttle_HUD               _HUD_notch_readout;
    private readonly IEnumerator                _simulation_cycle;
    
    private readonly TrainCar _unit;

    private readonly Action<float>   set_primary_notch, set_seconday_notch, set_supply_volts, set_motors_volts, set_total_load;
    private readonly Action<float>[] set_motor_group_load, set_motor_group_field;
    private readonly Action<float>   set_reverse_current_lamp;
    private readonly Action<float>   set_independent_brake, toggle_sander;

    private readonly contactors _contactors;

    private bool  _fast_notching_enabled = false, _jogging_mode_on = false, _jog_active = false, _cab_active = false;
    private bool  _line_contactors_on = false, _simulation_go = false;
    private int   _throttle = -1, _secondary_camshaft_notch = 1, _selector = -1, _field_position = -1;
    private Task? _single_notch_movement;
    private float _reverser_position = 0.5f, _fast_notching_current_limit = 250.0f, _BA1 = 0.0f, _BA2 = 0.0f;
    private float _last_integrity = -1.0f, _resistance_update_time = 0.0f, _unit_B_integrity = 1.0f;
    private float _voltmeter_reading = 0.0f, _maximum_load, _average_load_A, _average_load_B, _average_field_A, _average_field_B;
    private float _total_heat_emission_A, _total_heat_emission_B, _average_RPM, _average_EMF, _motors_volts, _jog_voltage, _total_draw;
    private float _total_torque_A, _total_torque_B, _idling_arc_damage;

    public const int camshaft_notches = 7, roll_over_to_1 = camshaft_notches + 1, roll_over_to_full = camshaft_notches + 2;

    public bool  contactor_on_click { get; set; } = false;
    public bool contactor_off_click { get; set; } = false;

    public unit_A_sim(Dictionary<string, Fuse> fuses, Dictionary<string, Port> ports, TrainCar unit, int random_seed)
        : base("unit_A_sim")
    {
        unit.brakeSystem.SetHandbrakePosition(1.0f, forced: true);  // Prevent spawned unit from rolling off when a player fast travels
        SimController? simulation = unit.SimController ?? throw new ArgumentNullException("No simulation component");

        _appliances          = grab_fuse(fuses, "fusebox.ELECTRONICS_MAIN"              );
        _control_air         = grab_fuse(fuses, "fusebox.CONTROL_AIR"                   );
        _main_breaker_closed = grab_fuse(fuses, "[MainBreakerContacts].CLOSED"          );
        _motor_breaker       = grab_fuse(fuses, "[MainBreakerContacts].MOTOR_POWER"     );
        _compressor_on       = grab_fuse(fuses, "[MainBreakerContacts].COMPRESSOR_POWER");
        power_supply_toggled += power_toggle;
        set_up_fuses(_appliances);
        _compressor_on.StateUpdated += compressor_power_toggle;

        _torque_A            = grab_port(ports, "traction.TORQUE_IN"                        );
        _wheel_RPM           = grab_port(ports, "traction.WHEEL_RPM_EXT_IN"                 );
        _integrity           = grab_port(ports, "[CustomSimulation].MOTOR_INTEGRITY"        );
        _traction_motor_load = grab_port(ports, "[CustomSimulation].MOTOR_LOAD"             );
        _traction_motor_RPM  = grab_port(ports, "[CustomSimulation].MOTOR_RPM"              );
        _traction_motor_EMF  = grab_port(ports, "[CustomSimulation].MOTOR_EMF"              );
        _idling_damage       = grab_port(ports, "[CustomSimulation].IDLING_DAMAGE"          );
        _jog_volts           = grab_port(ports, "[CustomSimulation].JOG_VOLTS"              );
        _relative_voltage    = grab_port(ports, "[CustomSimulation].RELATIVE_SUPPLY_VOLTAGE");
        _compressor_power    = grab_port(ports, "compressor.POWER_CONSUMPTION"              );

        const float variation = 0.01f;
        UnityEngine.Random.State old_state = UnityEngine.Random.state;
        UnityEngine.Random.InitState(random_seed);
        foreach (KeyValuePair<string, float> element in _base_element_resistances)
            _element_resistances[element.Key] = element.Value * UnityEngine.Random.Range(1.0f - variation, 1.0f + variation);
        float[] motor_EMF_variations = new float[motors], motor_torque_variations = new float[6];
        for (int motor_index = 0; motor_index < motors; ++motor_index)
        {
            motor_EMF_variations   [motor_index] = UnityEngine.Random.Range(1.0f - variation, 1.0f + variation);
            motor_torque_variations[motor_index] = UnityEngine.Random.Range(1.0f - variation, 1.0f + variation);
        }
        UnityEngine.Random.state = old_state;
        _circuit = circuit_compiler.trace(_element_resistances, _inductances, circuit_diagram).set_up_simulation(out _named_branches, out _contactor_locations);
        _resistor_grid   = new(ports, _named_branches);
        _inductor_shunts = new(       _named_branches);
        _named_branches["BAT"].EMF = battery_panel.battery_EMF;

        _torque_B              = grab_port(ports, "[internal_MU].TM4-6"            );
        _wheel_RPM_B           = grab_port(ports, "[internal_MU].WHEEL_RPM_FROM_B" );
        _traction_motor_load_B = grab_port(ports, "[CustomSimulation].MOTOR_LOAD_B");
        _traction_motor_heat_B = grab_port(ports, "[CustomSimulation].MOTOR_HEAT_B");
        _control_AB1           = grab_port(ports, "[internal_MU].CONTROL_AB1"      );
        _control_BA1           = grab_port(ports, "[internal_MU].CONTROL_BA1"      );
        _control_BA2           = grab_port(ports, "[internal_MU].CONTROL_BA2"      );

        _contactor_on_sound  = grab_port(ports, "[CustomSimulation].CONTACTOR_ON" );
        _contactor_off_sound = grab_port(ports, "[CustomSimulation].CONTACTOR_OFF");
        _contactors   = new(unit, this, _appliances, _control_air, _main_breaker_closed, _contactor_locations);
        _roof_bus     = new(ports, is_unit_A: true);
        _pantograph   = new(unit.gameObject, _roof_bus, _appliances, _control_air, _main_breaker_closed, ports);
        _main_breaker = new(_appliances, _control_air, ports, this);
        _pantograph.toggled         += publish_pantograph_state;
        _pantograph.sidepan_toggled += publish_pantograph_state;

        _traction_motors = new traction_motor[motors];
        for (int motor_number = 1; motor_number <= motors / 2; ++motor_number)
        {
            _traction_motors[motor_number - 1] = new(motor_number, motor_torque_variations[motor_number - 1], motor_EMF_variations[motor_number - 1],
                _named_branches);
        }
        for (int motor_number = motors / 2 + 1; motor_number <= motors; ++motor_number)
        {
            _traction_motors[motor_number - 1] = new(motor_number, motor_torque_variations[motor_number - 1], motor_EMF_variations[motor_number - 1],
                _named_branches);
        }
        _traction_motor_temperature = new(ports);
        _regenerative_field = new(this, grab_port(ports, "[CustomSimulation].EXCITER_RELATIVE_SPEED"));
        _blowers = new(
            _main_breaker_closed, 
            grab_port(ports, "[Blowers].BLOWERS_RELATIVE_SPEED"), 
            grab_port(ports, "tmHeat.TEMPERATURE"              ), 
            grab_port(ports, "[Blowers].MOTOR_COOLING_RATE"    ), 
            grab_port(ports, "[ResistorHeat].TEMPERATURE"      ), 
            grab_port(ports, "[Blowers].RESISTOR_COOLING_RATE" ), 
            this
        );
        _meter = new(unit, this, ports);

        control_stand new_control_stand = _control_stand = new(_appliances, ports);
        new_control_stand.register_handler(     "brake_cutout",                cab_activation, needs_power: false);
        new_control_stand.register_handler("independent_brake", synchronise_independent_brake, needs_power: false, default_setting: 1.0f);
        new_control_stand.register_handler(           "sander",            synchronise_sander, needs_power: false);
        set_independent_brake = new_control_stand.create_setter("independent_brake");
        toggle_sander         = new_control_stand.create_setter(           "sander");
        _red_light_controller = new(_appliances, ports);

        _throttle_controller = new(this);
        new_control_stand.register_handler("reverser_handle",      reverser_handler, default_setting: 0.5f);
        new_control_stand.register_handler("throttle_handle",      throttle_handler);
        new_control_stand.register_handler(   "field_handle", field_control_handler);
        new_control_stand.register_handler("selector_handle",      selector_handler, default_setting: (float) selector_modes.yard_power / selector_last_notch);

        new_control_stand.register_handler("front_pantograph_switch", toggle_front_pantograph );
        new_control_stand.register_handler( "back_pantograph_switch", toggle_back_pantograph  );
        new_control_stand.register_handler(    "left_sidepan_switch", toggle_left_sidepan     );
        new_control_stand.register_handler(   "right_sidepan_switch", toggle_right_sidepan    );
        new_control_stand.register_handler( "main_breaker_on_button", _main_breaker.toggle_on );
        new_control_stand.register_handler("main_breaker_off_button", _main_breaker.toggle_off, needs_power: false);
        new_control_stand.register_handler(   "fast_notching_switch", fast_notching_toggle    );
        new_control_stand.register_handler(    "blower_speed_switch", blower_speed_toggle     );

        set_supply_volts   = new_control_stand.create_delayed_setter("supply_volts", gauge_delay);
        set_motors_volts   = new_control_stand.create_delayed_setter("motors_volts", gauge_delay);
        set_total_load     = new_control_stand.create_delayed_setter(  "total_load", gauge_delay);
        set_primary_notch  = new_control_stand.create_wraparound_setter(  "primary_notch_hand", 1, camshaft_notches, 10.0f, 350.0f, gauge_delay);
        set_seconday_notch = new_control_stand.create_wraparound_setter("secondary_notch_hand", 1, camshaft_notches, 10.0f, 350.0f, gauge_delay);
        _HUD_notch_readout = new(new_control_stand.create_setter("throttle_HUD_readout"));
        set_motor_group_load  = new Action<float>[3];
        set_motor_group_field = new Action<float>[3];
        for (int group = 1; group <= 3; ++group)
        {
            set_motor_group_load [group - 1] = new_control_stand.create_delayed_setter( $"load_meter_{group}", gauge_delay);
            set_motor_group_field[group - 1] = new_control_stand.create_delayed_setter($"field_meter_{group}", gauge_delay);
        }
        _contactors._primary_controller.notch_changed += signal_primary_camshaft_notch;

        set_reverse_current_lamp        = new_control_stand.create_setter("reverse_current_lamp");
        _contactors.set_transition_lamp = new_control_stand.create_setter(     "transition_lamp");

        _unit       = unit;
        _simulation = simulation;
        simulation.SimulationFlow.TickEvent += update_gauges_and_external_ports;
        _control_BA1.ValueUpdatedInternally += MU_BA1_control;
        _control_BA2.ValueUpdatedInternally += MU_BA2_control;

#if CURRENT_TELEMETRY || VOLTAGE_TELEMETRY
        circuit.telemetry.set_up(_circuit, _named_branches, (string message) => Main.log(message));
#endif

        _simulation_cycle = simulation_cycle().GetEnumerator();
        publish_pantograph_state();
    }

    // Clients animate pantographs from these bits
    private void publish_pantograph_state()
    {
        bool pantograph_raised = !_pantograph.stowed, sidepan_deployed = !_pantograph.sidepan_stowed;
        if (port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_A_pantograph_raised) != pantograph_raised)
            toggle_port_signal(_control_AB1, (int) AB1_signals.unit_A_pantograph_raised, pantograph_raised);
        if (port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_A_sidepan_deployed) != sidepan_deployed)
            toggle_port_signal(_control_AB1, (int) AB1_signals.unit_A_sidepan_deployed, sidepan_deployed);
    }

    private void power_toggle(bool turn_on)
    {
        if (!turn_on)
        {
            _throttle = _field_position = _selector = -1;
            _reverser_position = 0.5f;
        }
        else
        {
            MU_BA1_control(_control_BA1.Value);
            MU_BA2_control(_control_BA2.Value);
        }
    }

    private void toggle_front_pantograph(float port_value)
    {
        if (!_pantograph.sidepan_stowed || port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_B_sidepan))
            return;
        _pantograph.toggle(port_value < 0.5f);
    }

    private void toggle_back_pantograph(float port_value)
    {
        if (!_pantograph.sidepan_stowed || port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_B_sidepan))
            return;
        toggle_port_signal(_control_AB1, (int) AB1_signals.unit_B_pantograph, port_value >= 0.5f);
    }

    private void toggle_right_sidepan(float port_value)
    {
        if (!_pantograph.stowed || port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_B_pantograph))
            return;
        _pantograph.sidepan_toggle(port_value < 0.5f);
    }
    
    private void toggle_left_sidepan(float port_value)
    {
        if (!_pantograph.stowed || port_value_signal_active(_control_AB1.Value, (int) AB1_signals.unit_B_pantograph))
            return;
        toggle_port_signal(_control_AB1, (int) AB1_signals.unit_B_sidepan, port_value >= 0.5f);
    }

    private void fast_notching_toggle(float port_value)
    {
        _fast_notching_enabled = port_value >= 0.5f;
    }

    private void blower_speed_toggle(float port_value)
    {
        _blowers.full_speed_mode = port_value >= 0.5f;
    }

    private void signal_primary_camshaft_notch(int current_notch)
    {
        set_port_signal(_control_AB1, (int) AB1_signals.unit_A_camshaft_notch, (int) AB1_shift.unit_A_camshaft_notch, current_notch);
    }

    private void set_secondary_camshaft_target_notch(int target_notch)
    {
        set_port_signal(_control_AB1, (int) AB1_signals.unit_B_camshaft_notch,
            (int) AB1_shift.unit_B_camshaft_notch, target_notch);
    }

    private int get_secondary_camshaft_current_notch(float BA1)
    {
        int secondary_notch = extract_signal_from_port_value(BA1, (int) BA1_signals.unit_B_camshaft_notch,
            (int) BA1_shift.unit_B_camshaft_notch);
        return Math.Max(1, Math.Min(secondary_notch, camshaft_notches));
    }

    private void compressor_power_toggle(bool turn_on)
    {
        if (multiplayer.processing_packet)
        {
            multiplayer.defer(() => compressor_power_toggle(turn_on));
            return;
        }
        toggle_port_signal(_control_AB1, (int) AB1_signals.compressor_power, turn_on);
    }

    private void synchronise_independent_brake(float raw_handle_position)
    {
        set_port_signal(_control_AB1, (int) AB1_signals.independent_brake, (int) AB1_shift.independent_brake, 
            Mathf.RoundToInt(raw_handle_position * independent_brake_last_notch));
    }
    
    private void synchronise_sander(float sander_switch)
    {
        toggle_port_signal(_control_AB1, (int) AB1_signals.sander, sander_switch >= 0.5f);
    }

    private void reverser_handler(float raw_reverser, bool selector_switched)
    {
        if (!is_powered)
        {
            _reverser_position = 0.5f;
            return;
        }
        _reverser_position = (_selector is (int) selector_modes.rheostatic_brake) 
            ? (_contactors._reverser.current_notch - 1) 
            : (2 - _contactors._reverser.current_notch);
        if (!selector_switched && Mathf.Abs(raw_reverser - _reverser_position) < 0.1f)
            return;
        _reverser_position = raw_reverser;
        Main.log($"RevA {_reverser_position}");
        if (_selector is (int) selector_modes.rheostatic_brake)
            raw_reverser = 1.0f - raw_reverser;
        if (raw_reverser >= 0.7f)
            _contactors._reverser.target_notch = 1;
        else if (raw_reverser <= 0.3f)
            _contactors._reverser.target_notch = 2;
    }

    private void reverser_handler(float raw_reverser)
    {
        if (_cab_active)
            reverser_handler(raw_reverser, selector_switched: false);
    }

    private void throttle_handler(float raw_throttle)
    {
        if (!is_powered)
        {
            _throttle = -1;
            return;
        }
        int wheel_position = Mathf.RoundToInt(raw_throttle * throttle_last_notch);
        if (wheel_position > 0 && wheel_position == _throttle)
            return;
        _throttle = wheel_position;
        switch (wheel_position)
        {
            case 0:
                _throttle_controller.roll_camshafts_over();
                break;

            case 1:
                _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
                _throttle_controller.run_down();
                break;

            case 2:
                _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
                if (_single_notch_movement == null || _single_notch_movement.IsCompleted)
                    _single_notch_movement = _throttle_controller.notch_down();
                break;

            case 3:
                _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
                _ = _throttle_controller.unlock_camshafts(continuous_run: false);
                break;

            case 4:
                _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
                if (_single_notch_movement == null || _single_notch_movement.IsCompleted)
                    _single_notch_movement = _throttle_controller.notch_up();
                break;

            case 5:
                _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
                _throttle_controller.run_up();
                break;
        }
    }

    private void field_control_handler(float raw_field_position)
    {
        if (!is_powered)
        {
            _field_position = -1;
            return;
        }
        int handle_postion = Mathf.RoundToInt(raw_field_position * field_handle_last_notch);
        //if (_field_position == handle_postion)
        //    return;
        _field_position = handle_postion;
        if (_selector is not (int) selector_modes.series_regenerative and not (int) selector_modes.parallel_regenerative)
        {
            _named_branches["EXT"].EMF = 0.0f;
            _contactors.switch_field_contactors(handle_postion);
        }
    }

    private void selector_handler(float raw_selector_position)
    {
        if (!is_powered)
        {
            _selector = -1;
            return;
        }
        int handle_postion = Mathf.RoundToInt(raw_selector_position * selector_last_notch);
        int selector_shaft_position = _contactors._selector_motor.current_notch;
        _selector = (selector_shaft_position == 8) ? (int) selector_modes.parallel_power : (selector_shaft_position - 1);
        if (_selector == handle_postion)
            return;
        _selector = handle_postion;
        _main_breaker.trip_if_all_pantographs_retracted();
        reverser_handler(_reverser_position, selector_switched: true);  // Reverser needs to be flipped when changing to or from rheostatic braking mode
        _contactors.switch_selector_contactors(handle_postion);
        if (handle_postion >= (int) selector_modes.rheostatic_brake)
            _contactors.switch_field_contactors(_field_position);
        _fast_notching_current_limit = handle_postion switch
        {
            (int) selector_modes.yard_power            => 400.0f,
            (int) selector_modes.series_power          => 300.0f,
            (int) selector_modes.parallel_power        => 250.0f,
            (int) selector_modes.rheostatic_brake      => 250.0f,
            (int) selector_modes.series_regenerative   => 250.0f,
            (int) selector_modes.parallel_regenerative => 250.0f,
            _ => throw new InvalidOperationException($"Improper selector position {handle_postion}")
        };
    }

    private void cab_activation(float valve)
    {
        if (valve < 0.5f)
            _cab_active = false;
        else if (!_cab_active)
        {
            _cab_active = true;
            throttle_handler     (0.0f);
            field_control_handler(0.0f);
            selector_handler((float) selector_modes.yard_power / selector_last_notch);
        }
    }

    private void handle_relay(float BA1, BA1_signals signal, BA1_shift signal_shift, float last_notch, 
        Action<float> handle)
    {
        int notch = extract_signal_from_port_value(BA1, (int) signal, (int) signal_shift);
        Main.log($"{signal} {notch}");
        handle(notch / last_notch);
    }

    private void MU_BA1_control(float BA1)
    {
        if (disposed)
            return;
        _BA1 = BA1;     // Ensure up-to-date value when recursive calls are generated via port/fuse events
        _appliances.ChangeState (port_value_signal_active(_BA1, (int) BA1_signals.battery           ));
        _control_air.ChangeState(port_value_signal_active(_BA1, (int) BA1_signals.control_air_usable));
        
        bool breaker_trip = port_value_signal_active(_BA1, (int) BA1_signals.breaker_trip);
        if (breaker_trip)
            _main_breaker.trip();
        else if (_main_breaker_closed.State && !port_value_signal_active(_BA1, (int) BA1_signals.pantograph_up))
            _main_breaker.trip_if_all_pantographs_retracted();

        if (!_cab_active)
        {
            if (!breaker_trip && port_value_signal_active(_BA1, (int) BA1_signals.breaker_engage))
                _main_breaker.toggle_on(1.0f);
            
            float unit_B_reverser = 1.0f - extract_signal_from_port_value(_BA1, (int) BA1_signals.reverser, (int) BA1_shift.reverser) / 2.0f;
            Main.log($"Rev {unit_B_reverser}");
            reverser_handler(unit_B_reverser, selector_switched: false);
            handle_relay(_BA1, BA1_signals.throttle, BA1_shift.throttle, throttle_last_notch    ,      throttle_handler);
            handle_relay(_BA1, BA1_signals.field   , BA1_shift.field   , field_handle_last_notch, field_control_handler);
            handle_relay(_BA1, BA1_signals.selector, BA1_shift.selector, selector_last_notch    ,      selector_handler);
        }
        set_independent_brake(extract_signal_from_port_value(_BA1, (int) BA1_signals.independent_brake, 
            (int) BA1_shift.independent_brake) / independent_brake_last_notch);
        toggle_sander(port_value_signal_active(_BA1, (int) BA1_signals.sander) ? 1.0f : 0.0f);

        _secondary_camshaft_notch = get_secondary_camshaft_current_notch(_BA1);
        _contactors._secondary_camshaft.switch_contactors(_secondary_camshaft_notch);
        _contactors.switch_primary_contactors(_contactors._primary_controller.current_notch);   // Switch shunting notches at primary #1
    }

    private void MU_BA2_control(float BA2)
    {
        _BA2 = BA2;     // Ensure up-to-date value when recursive calls are generated via port/fuse events
        if (!_cab_active)
        {
            toggle_front_pantograph(port_value_signal_active(_BA2, (int) BA2_signals.back_pantograph ) ? 1.0f : 0.0f);
            toggle_back_pantograph (port_value_signal_active(_BA2, (int) BA2_signals.front_pantograph) ? 1.0f : 0.0f);
            toggle_right_sidepan   (port_value_signal_active(_BA2, (int) BA2_signals.left_sidepan    ) ? 1.0f : 0.0f);
            toggle_left_sidepan    (port_value_signal_active(_BA2, (int) BA2_signals.right_sidepan   ) ? 1.0f : 0.0f);
            
            fast_notching_toggle(port_value_signal_active(_BA2, (int) BA2_signals.fast_notching) ? 1.0f : 0.0f);
            blower_speed_toggle (port_value_signal_active(_BA2, (int) BA2_signals.blower_mode  ) ? 1.0f : 0.0f);
        }
        _jogging_mode_on  = port_value_signal_active(_BA2, (int) BA2_signals.jog);
        _unit_B_integrity = extract_signal_from_port_value(_BA2, (int) BA2_signals.motor_integrity, (int) BA2_shift.motor_integrity)
            / 4095.0f;
        if (_throttle > 0)
            _contactors.toggle_traction_motors(turn_on: _main_breaker_closed.State);
    }

    private void calculate_combined_unit_motor_performance(bool is_unit_A, traction_motor[] traction_motors, 
        ref float RPM_sum, ref float load_sum, ref float maximum_load, ref float field_sum, ref float EMF_sum,
        out float total_torque, out float total_heat)
    {
        int first_motor = is_unit_A ? 0 : 3;
        int last_motor  = first_motor + 2;
        
        total_torque = total_heat = 0.0f;
        for (int motor_index = first_motor; motor_index <= last_motor; ++motor_index)
        {
            traction_motor motor = traction_motors[motor_index];
            total_torque += motor.wheel_torque;
            RPM_sum      += motor.RPM;
            load_sum     += motor.load_current;
            maximum_load  = Mathf.Max(maximum_load, Mathf.Abs(motor.load_current));
            field_sum    += motor.field_current;
            EMF_sum      += motor.EMF;
            total_heat   += motor.heat_emission;
        }
    }

    private void set_powertrain_damage_resistance(float delta_time)
    {
        _resistance_update_time -= delta_time;
        float current_integrity  = Mathf.Min(_integrity.Value, _unit_B_integrity), integrity_change = _last_integrity - current_integrity;
        if (integrity_change > 0.001f && _resistance_update_time <= 0.0f || integrity_change <= -0.01f)
        {
            _named_branches["EPS"].closed_resistance = 0.001f + ((current_integrity >= 0.5f) ? 0.0f : ((0.5f - current_integrity) * 10.0f));
            //Main.log($"{_integrity.Value} {_unit_B_integrity} {_named_branches["EPS"].closed_resistance} ohm");
            _resistance_update_time = 10.0f;
            _last_integrity         = current_integrity;
        }
    }

    private IEnumerable simulation_cycle()
    {
        check_if_disposed();
        
        contactors        all_contactors   = _contactors;
        blower_controller blowers          = _blowers;
        exciter           field_generator  = _regenerative_field;
        branch_user       motor_voltmeter  = _named_branches["VM34"], supply = _named_branches["EPS"], battery = _named_branches["BAT"];
        branch_user[]     resistor_measure = new branch_user[motors / 2], resistor_shunts = new branch_user[motors / 2];
        for (int resistor_group_index = 1; resistor_group_index <= motors / 2; ++resistor_group_index)
        {
            resistor_measure[resistor_group_index - 1] = _named_branches[$"VR{resistor_group_index}"];
            resistor_shunts [resistor_group_index - 1] = _named_branches[ $"L{resistor_group_index}"];
        }
            
        while (!_simulation_go)
            yield return null;
        int current_cycle = 0, last_recorded_cycle = -1;
        while (true)
        {
            float delta_time    = (current_cycle - last_recorded_cycle) * Time.fixedDeltaTime;
            last_recorded_cycle =  current_cycle;

            float current_draw;
            bool  jog = _jogging_mode_on && !is_powered;
            if (jog)
            {
                if (!_jog_active)
                {
                    all_contactors.toggle_jogging(turn_on: true);
                    _jog_active = true;
                }
                current_draw = 0.0f;
                _jog_voltage = battery_panel.battery_EMF - battery.current * battery_panel.battery_internal_resistance;
                _pantograph.simulate(delta_time, 0.0f);
            }
            else
            {
                if (_jog_active)
                {
                    all_contactors.toggle_jogging(turn_on: false);
                    _jog_voltage = 0.0f;
                    _jog_active  = false;
                }
                current_draw = supply.current + blowers.current_draw + field_generator.current_draw;
                if (supply.EMF > 1.0f)
                    current_draw += _compressor_power.Value / supply.EMF;
                _pantograph.simulate(delta_time, current_draw);
            }
            _total_draw = current_draw;
        
            if (!jog && !_main_breaker_closed.State && _roof_bus.voltage < 10.0f && supply.EMF < 10.0f && _wheel_RPM.Value < 20.0f 
                && blowers.motor_current < 10.0f && blowers.relative_speed < 0.01f && field_generator.relative_speed < 0.01f)
            {
                _total_torque_A = _total_torque_B = _resistance_update_time = _voltmeter_reading     = _motors_volts    = 0.0f; 
                _maximum_load   = _average_load_A = _average_field_A        = _average_load_B        = _average_field_B = 0.0f;
                _average_RPM    = _average_EMF    = _total_heat_emission_A  = _total_heat_emission_B = 0.0f;
                _meter.count_energy(delta_time, 0.0f, 0.0f);    // Required to properly track ownership changes
                ++current_cycle;
                yield return null;
            }
            else
            {
                int             selector = _selector;
                bool rheostatic_brake_on = selector is (int) selector_modes.rheostatic_brake;

                int   selector_notch    = all_contactors._selector_motor.current_notch;
                float motors_volts      = (selector_notch == 4) ? 0.0f : Mathf.Abs(motor_voltmeter.voltage_drop);
                _motors_volts           = motors_volts;
                supply.EMF              = rheostatic_brake_on ? 0.0f : _roof_bus.voltage;
                float voltmeter_reading = rheostatic_brake_on ? blowers.fan_voltage : Mathf.Max(supply.EMF - supply.current / supply.conductance, 0.0f);
                _voltmeter_reading      = voltmeter_reading;
                bool  regenerative_on   = selector is (int) selector_modes.series_regenerative or (int) selector_modes.parallel_regenerative;
                float RPM_sum     = 0.0f, load_A_sum  = 0.0f, load_B_sum = 0.0f, maximum_load = 0.0f; 
                float field_A_sum = 0.0f, field_B_sum = 0.0f, EMF_sum    = 0.0f;
                traction_motor[] traction_motors = _traction_motors;
                calculate_combined_unit_motor_performance(is_unit_A:  true, traction_motors, ref RPM_sum, 
                    ref load_A_sum, ref maximum_load, ref field_A_sum, ref EMF_sum,
                    out _total_torque_A, out _total_heat_emission_A);
                calculate_combined_unit_motor_performance(is_unit_A: false, traction_motors, ref RPM_sum, 
                    ref load_B_sum, ref maximum_load, ref field_B_sum, ref EMF_sum,
                    out _total_torque_B, out _total_heat_emission_B);
                bool line_contactor1_on = all_contactors._line_contactor.engaged, line_contactor2_on = all_contactors._line_contactor2.engaged;
                float maximum_EMF;
                int   motor_index;
                if (!line_contactor1_on && !line_contactor2_on)
                    maximum_EMF = 0.0f;
                else
                {
                    switch (selector_notch)
                    {
                        case 3:
                            maximum_EMF = 0.0f;
                            for (motor_index = 5; motor_index >= 0; --motor_index)
                                maximum_EMF = Mathf.Max(maximum_EMF, Mathf.Abs(traction_motors[motor_index].EMF));
                            break;

                        case 4:
                            maximum_EMF = 0.0f;
                            for (motor_index = 5; motor_index >= 0; --motor_index)
                                maximum_EMF += Mathf.Abs(traction_motors[motor_index].EMF);
                            break;

                        default:
                            maximum_EMF = motors_volts;
                            break;
                    }
                }
                _average_RPM     =     RPM_sum /  motors;
                _average_EMF     =     EMF_sum /  motors;
                _average_load_A  =  load_A_sum / (motors >> 1);
                _average_load_B  =  load_B_sum / (motors >> 1);
                _average_field_A = field_A_sum / (motors >> 1);
                _average_field_B = field_B_sum / (motors >> 1);
                _maximum_load    = maximum_load;

                bool to_idle        = !line_contactor1_on && !line_contactor2_on && _line_contactors_on;
                _line_contactors_on =  line_contactor1_on ||  line_contactor2_on;
                if (to_idle && maximum_load > minimum_idling_current)
                {
                    float idling_damage = (maximum_idling_damage / (maximum_idling_current - minimum_idling_current)) 
                                                                 * (          maximum_load - minimum_idling_current);
                    _idling_arc_damage += Mathf.Clamp(idling_damage * UnityEngine.Random.Range(0.8f, 1.2f), 0.0f, maximum_idling_damage);
                }
                //Main.log($"ID = {_idling_arc_damage}");
        
                _main_breaker.trip_if_operating_parameters_exceeded(voltmeter_reading, Mathf.Max(motors_volts, maximum_EMF), maximum_load, _total_draw);
                _compressor_on.ChangeState(voltmeter_reading >= 1000.0f && _main_breaker_closed.State);
                blowers.active                = Mathf.Abs(_reverser_position - 0.5f) > 0.1f;
                blowers.rheostatic_braking_on = rheostatic_brake_on;
                blowers.motor_current         = maximum_load;
                blowers.line_voltage          = rheostatic_brake_on ? motors_volts : voltmeter_reading;
                blowers.simulate(delta_time);
                _meter.count_energy(delta_time, voltmeter_reading, rheostatic_brake_on ? 0.0f : _total_draw);
                _resistor_grid.simulate();
                resistor_heat.simulate_overheat_damage(delta_time, _resistor_grid);
                set_powertrain_damage_resistance(delta_time);
                if (regenerative_on || field_generator.relative_speed >= 0.01f)
                    field_generator.simulate(delta_time, regenerative_on && _throttle >= 1, _field_position, voltmeter_reading, motors_volts);
                
                float wheel_RPM_A = _wheel_RPM.Value, wheel_RPM_B = _wheel_RPM_B.Value;

                // Self-induction step: sample final steady-state currents
                _circuit.simulate(permit_commutation: true);
                ++current_cycle;
                yield return null;
#if CURRENT_TELEMETRY || VOLTAGE_TELEMETRY
                Main.log("Final state");
#endif
#if CURRENT_TELEMETRY
                circuit.telemetry.log_sorted_currents(_circuit, minimum_current, minimum_log_current);
#endif
#if VOLTAGE_TELEMETRY
                circuit.telemetry.log_sorted_voltages(_circuit);
#endif
                for (int resistor_group_index = 2; resistor_group_index >= 0; --resistor_group_index)
                    resistor_shunts[resistor_group_index].set_time_constant(resistor_measure[resistor_group_index].voltage_drop);
                _inductor_shunts.set_time_constants();
                _circuit.establish_self_induction(delta_time);

                // Motor back EMF and actual currents step
                _circuit.simulate(permit_commutation: false);
                ++current_cycle;
                yield return null; 
#if CURRENT_TELEMETRY || VOLTAGE_TELEMETRY
                Main.log("Current state");
#endif
#if CURRENT_TELEMETRY
                circuit.telemetry.log_sorted_currents(_circuit, minimum_current, minimum_log_current);
#endif
#if VOLTAGE_TELEMETRY
                circuit.telemetry.log_sorted_voltages(_circuit);
#endif
                _circuit.establish_currents();
                bool kickstarters_on = rheostatic_brake_on && _throttle >= 1;
                for (motor_index = motors / 2 - 1; motor_index >= 0; --motor_index)
                    traction_motors[motor_index].simulate(kickstarters_on, wheel_RPM_A); 
                for (motor_index = motors / 2; motor_index < motors; ++motor_index)
                    traction_motors[motor_index].simulate(kickstarters_on, wheel_RPM_B); 
            }
        }
    }

    public void simulate()
    {
        _simulation_cycle.MoveNext();
    }

    private void update_gauges_and_external_ports()
    {
        _simulation_go = true;
        float primary_current_position = _contactors._primary_controller.current_position;
        set_primary_notch ( primary_current_position);
        set_seconday_notch(_secondary_camshaft_notch);
        _HUD_notch_readout.update(Mathf.RoundToInt(primary_current_position), _secondary_camshaft_notch);
        _contactor_on_sound.Value  =  contactor_on_click ? 1.0f : 0.0f;
        _contactor_off_sound.Value = contactor_off_click ? 1.0f : 0.0f;
        contactor_on_click         = contactor_off_click = false;
        toggle_port_signal(_control_AB1, (int) AB1_signals.contactor_on , false);
        toggle_port_signal(_control_AB1, (int) AB1_signals.contactor_off, false);

        _jog_volts.Value        = _jog_voltage;
        _relative_voltage.Value = _voltmeter_reading / 1500.0f;
        set_total_load  (       _total_draw);
        set_supply_volts(_voltmeter_reading);
        set_motors_volts(     _motors_volts);
        if (_maximum_load < 10.0f)
        {
            set_reverse_current_lamp(0.0f);
            toggle_port_signal(_control_AB1, (int) AB1_signals.reverse_current, false);
        }
        else
        {
            float average_load, average_field;
            if (_average_load_A > _average_load_B)
            {
                average_load  = _average_load_A;
                average_field = _average_field_A;
            }
            else
            {
                average_load  = _average_load_B;
                average_field = _average_field_B;
            }
            bool reverse_current = average_load * average_field * (_reverser_position - 0.5f) < 0.0f;
            set_reverse_current_lamp(reverse_current ? 1.0f : 0.0f);
            toggle_port_signal(_control_AB1, (int) AB1_signals.reverse_current, reverse_current);
        }
        traction_motor[] traction_motors = _traction_motors;
        for (int group_index = 2; group_index >= 0; --group_index)
        {
            set_motor_group_load [group_index](traction_motors[group_index << 1].load_current );
            set_motor_group_field[group_index](traction_motors[group_index << 1].field_current);
        }
        _traction_motor_load.Value   = _average_load_A;
        _traction_motor_load_B.Value = _average_load_B;
        _traction_motor_heat_B.Value = _total_heat_emission_B;
        _traction_motor_RPM.Value    = _average_RPM;
        _traction_motor_EMF.Value    = _average_EMF;
            
        _torque_A.Value = _total_torque_A;
        _torque_B.Value = _total_torque_B;

        _idling_damage.Value = _idling_arc_damage;
        _idling_arc_damage   = 0.0f;

        _pantograph.update_external_ports();
        _blowers.update_external_ports();
        _regenerative_field.update_external_ports();
        _traction_motor_temperature.simulate(_total_heat_emission_A, _average_RPM);
    }

    public void shut_down()
    {
        _main_breaker.trip();
    }

    public void purge(bool session_end)
    {
        if (!disposed)
        {
            base.Dispose();
            if (_simulation_cycle is IDisposable cycle_program)
                cycle_program.Dispose();
            _meter.deregister_tracker(ownership_change: false, session_end);
            _pantograph.Dispose();
            _roof_bus.Dispose();
            _main_breaker.Dispose();
            _blowers.Dispose();
            _contactors.Dispose();
            _control_stand.Dispose();
            _red_light_controller.Dispose();
            _simulation.SimulationFlow.TickEvent -= update_gauges_and_external_ports;
            _control_BA1.ValueUpdatedInternally  -= MU_BA1_control;
            _control_BA2.ValueUpdatedInternally  -= MU_BA2_control;
        }
    }

    public override void Dispose()
    {
        purge(session_end: false);
    }
}
