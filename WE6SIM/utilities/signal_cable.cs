// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;

using LocoSim.Implementations;

namespace electric_sim.utilities;

internal static class signal_cable
{
    public enum AB1_shift 
    { 
        unit_B_pantograph = 0,
        unit_B_sidepan    = 1, 
        main_breaker      = 2,
        compressor_supply = 3, 
        sander            = 4,
        contactor_off     = 5,
        contactor_on      = 6,
        reverse_current   = 7,
        transition        = 8,
        motor_breaker     = 9,
        
        unit_A_pantograph_raised = 10,   // Actual pantograph state, for multiplayer clients
        unit_A_sidepan_deployed  = 11,

        independent_brake     = 14,
        unit_A_camshaft_notch = 17,
        unit_B_camshaft_notch = 20, 
    };
    public enum AB1_signals
    {
        unit_B_pantograph = 0x1 << AB1_shift.unit_B_pantograph,
        unit_B_sidepan    = 0x1 << AB1_shift.unit_B_sidepan,
        main_breaker      = 0x1 << AB1_shift.main_breaker,
        compressor_power  = 0x1 << AB1_shift.compressor_supply,
        sander            = 0x1 << AB1_shift.sander,
        contactor_off     = 0x1 << AB1_shift.contactor_off,
        contactor_on      = 0x1 << AB1_shift.contactor_on,
        reverse_current   = 0x1 << AB1_shift.reverse_current,
        transition        = 0x1 << AB1_shift.transition,
        motor_breaker     = 0x1 << AB1_shift.motor_breaker,

        unit_A_pantograph_raised = 0x1 << AB1_shift.unit_A_pantograph_raised,
        unit_A_sidepan_deployed  = 0x1 << AB1_shift.unit_A_sidepan_deployed,

        independent_brake     = 0x07 << AB1_shift.independent_brake,
        unit_A_camshaft_notch = 0x07 << AB1_shift.unit_A_camshaft_notch,
        unit_B_camshaft_notch = 0x0F << AB1_shift.unit_B_camshaft_notch
    };
    public enum BA1_shift 
    { 
        pantograph     = 0,
        battery        = 1,
        control_air    = 2,
        sander         = 3,
        breaker_engage = 4,
        breaker_trip   = 5,

        reverser              = 6,
        throttle              = 8,
        field                 = 11,
        selector              = 15,
        independent_brake     = 18,
        unit_B_camshaft_notch = 21 
    };
    public enum BA1_signals
    {
        pantograph_up         = 0x1 << BA1_shift.pantograph,
        battery               = 0x1 << BA1_shift.battery,
        control_air_usable    = 0x1 << BA1_shift.control_air,
        sander                = 0x1 << BA1_shift.sander,
        breaker_engage        = 0x1 << BA1_shift.breaker_engage,
        breaker_trip          = 0x1 << BA1_shift.breaker_trip,
        reverser              = 0x3 << BA1_shift.reverser,
        throttle              = 0x7 << BA1_shift.throttle,
        field                 = 0xF << BA1_shift.field,
        selector              = 0x7 << BA1_shift.selector,
        independent_brake     = 0x7 << BA1_shift.independent_brake,
        unit_B_camshaft_notch = 0x7 << BA1_shift.unit_B_camshaft_notch
    }
    public enum BA2_shift
    {
        unit_B_active_motors = 0,
        front_pantograph     = 3,
        back_pantograph      = 4,
        right_sidepan        = 5,
        left_sidepan         = 6,
        fast_notching        = 7,
        blower_mode          = 8,
        jog                  = 9,

        unit_B_pantograph_raised = 10,   // Actual pantograph state, for multiplayer clients
        unit_B_sidepan_deployed  = 11,

        motor_integrity = 12
    }
    public enum BA2_signals
    {
        unit_B_active_motors = 0x7 << BA2_shift.unit_B_active_motors,
        front_pantograph     = 0x1 << BA2_shift.front_pantograph,
        back_pantograph      = 0x1 << BA2_shift.back_pantograph,
        right_sidepan        = 0x1 << BA2_shift.right_sidepan,
        left_sidepan         = 0x1 << BA2_shift.left_sidepan,
        fast_notching        = 0x1 << BA2_shift.fast_notching,
        blower_mode          = 0x1 << BA2_shift.blower_mode,
        jog                  = 0x1 << BA2_shift.jog,

        unit_B_pantograph_raised = 0x1 << BA2_shift.unit_B_pantograph_raised,
        unit_B_sidepan_deployed  = 0x1 << BA2_shift.unit_B_sidepan_deployed,

        motor_integrity = 0xFFF << BA2_shift.motor_integrity
    }

    private static void check_signal_mask(int signal_mask)
    {
        if (signal_mask is < 0 or >= (1 << 24))
            throw new ArgumentOutOfRangeException("Signal bits cannot go beyond bit #23");
    }

    public static void toggle_port_signal(Port port, int signal_mask, bool toggle_on)
    {
        check_signal_mask(signal_mask);
        int current_setting = (int) port.Value;
        if (toggle_on)
            current_setting |= signal_mask;
        else
            current_setting &= ~signal_mask;
        port.Value = current_setting;
    }

    public static void set_port_signal(Port port, int signal_mask, int signal_shift, int signal_value)
    {
        check_signal_mask(signal_mask);
        signal_value <<= signal_shift;
        if (signal_value < 0 || signal_value > signal_mask)
            throw new ArgumentOutOfRangeException("Signal value doesn't fit into allocated bits");
        int signal_field = ((int) port.Value) & ~signal_mask;
        port.Value = signal_field | signal_value;
    }

    /*
    public static bool port_signal_active(Port port, int signal_mask)
    {
        return port_value_signal_active(port.Value, signal_mask);
    }
    */

    public static bool port_value_signal_active(float port_value, int signal_mask)
    {
        check_signal_mask(signal_mask);
        return (((int) port_value) & signal_mask) != 0;
    }

    public static int extract_signal_from_port_value(float port_value, int signal_mask, int signal_shift)
    {
        check_signal_mask(signal_mask);
        int shifted_value = ((int) port_value) & signal_mask;
        return shifted_value >> signal_shift;
    }
}
