// Distributed under terms and conditions of CC0 licence. See LICENCE_CC0.txt for details.

using System;
using System.Collections.Generic;

using UnityEngine;

using electric_sim.utilities;

using static electric_sim.circuit_sim.circuit;

namespace electric_sim.devices;

public class traction_motor
{
    const float max_flux = 300.0f, min_flux = 1.0f, mid_flux_factor = 1.45f, kickstarter_winding_flux = 10.0f;
    const float kickstarter_on_maximum_current = 50.0f, kickstarter_off_minimum_current = 100.0f;
    const float torque_factor = 0.0347f, EMF_factor = 0.003634f;

    private static readonly float magnetisation_A, magnetisation_B, magnetisation_C, saturation_slope, saturation_offset;

    private readonly branch_user _armature_branch, _field1_branch, _field2_branch;
    private readonly float       _armature_resistance, _field1_resistance, _field2_resistance, _torque_factor, _EMF_factor;
    private readonly bool        _has_kickstarter;

    private bool  _dynamic_brake_kickstarter_winding_on = false;
    private float _last_voltage_drop                    = 0.0f;

    public const float gear_ratio = 5.36f, armature_part = 0.65f, field_partitioning = 0.75f;
    public const float internal_resistance      = 0.21f;
    public const float base_armature_resistance = internal_resistance * (       armature_part);   // Includes both rotor and compensating winding
    public const float base_field1_resistance   = internal_resistance * (1.0f - armature_part) * (1.0f - field_partitioning);
    public const float base_field2_resistance   = internal_resistance * (1.0f - armature_part) * (       field_partitioning);
    public const float inductance          = 0.1f;
    public const float armature_inductance = inductance * (       armature_part);
    public const float field1_inductance   = inductance * (1.0f - armature_part) * (1.0f - field_partitioning);
    public const float field2_inductance   = inductance * (1.0f - armature_part) * (       field_partitioning);

    public float RPM           { get; private set; }
    public float wheel_torque  { get; private set; }
    public float EMF           { get; private set; }
    public float heat_emission { get; private set; }
    public float load_current  { get; private set; }
    public float field_current { get; private set; }

#if DEBUG
    private readonly int _motor_number;
    public static Action<string>? print;
#endif

    private static float calculate_3x3_determinant(float[,] determinant)
    {
        assert.condition(determinant.GetLength(0) == 3 && determinant.GetLength(1) == 3);
        return 
        (
              determinant[0, 0] * determinant[1, 1] * determinant[2, 2]
            + determinant[0, 1] * determinant[1, 2] * determinant[2, 0]
            + determinant[0, 2] * determinant[1, 0] * determinant[2, 1]
        )
        - 
        (
              determinant[0, 0] * determinant[1, 2] * determinant[2, 1]
            + determinant[0, 1] * determinant[1, 0] * determinant[2, 2]
            + determinant[0, 2] * determinant[1, 1] * determinant[2, 0]
        );
    }

    static traction_motor()
    {
        const float max_excitation  = max_flux                       , mid_excitation  = max_flux / 2.0f;
        const float max_excitation2 = max_excitation * max_excitation, mid_excitation2 = mid_excitation * mid_excitation;
        const float mid_flux        = (min_flux + max_flux) / 2.0f * mid_flux_factor;

        float[,] main_determinant = new float[,]
        {
            {            0.0f,           0.0f, 1.0f },
            { mid_excitation2, mid_excitation, 1.0f },
            { max_excitation2, max_excitation, 1.0f }
        };
        float[,] A_determinant = new float[,]
        {
            { min_flux,           0.0f, 1.0f },
            { mid_flux, mid_excitation, 1.0f },
            { max_flux, max_excitation, 1.0f }
        };
        float[,] B_determinant = new float[,]
        {
            {            0.0f, min_flux, 1.0f },
            { mid_excitation2, mid_flux, 1.0f },
            { max_excitation2, max_flux, 1.0f }
        };
        float[,] C_determinant = new float[,]
        {
            {            0.0f,           0.0f, min_flux },
            { mid_excitation2, mid_excitation, mid_flux },
            { max_excitation2, max_excitation, max_flux }
        };
        
        float main_value = calculate_3x3_determinant(main_determinant);
        assert.condition(main_value != 0.0f);
        magnetisation_A   = calculate_3x3_determinant(A_determinant) / main_value;
        magnetisation_B   = calculate_3x3_determinant(B_determinant) / main_value;
        magnetisation_C   = calculate_3x3_determinant(C_determinant) / main_value;
        saturation_slope  = 2.0f * magnetisation_A * max_excitation + magnetisation_B;
        saturation_offset = max_flux - saturation_slope * max_excitation;
    }

    private static float field_flux(float current)
    {
        current = Mathf.Abs(current);
        if (current >= max_flux)
            return saturation_slope * current + saturation_offset;
        return magnetisation_A * current * current + magnetisation_B * current + magnetisation_C;
    }

    public traction_motor(int motor_number, float torque_multiplier, float EMF_multiplier, 
        Dictionary<string, branch_user> named_branches)
    {
        assert.condition(motor_number >= 1 && motor_number <= 6);
        _armature_branch = named_branches[$"MA{motor_number}" ];
        _field1_branch   = named_branches[$"MF{motor_number}a"];
        _field2_branch   = named_branches[$"MF{motor_number}b"];

        assert.condition(_armature_branch.closed_conductance > 0.0f 
                 &&   _field1_branch.closed_conductance > 0.0f
                 &&   _field2_branch.closed_conductance > 0.0f);
        _armature_resistance = _armature_branch.closed_resistance;
        _field1_resistance   =   _field1_branch.closed_resistance;
        _field2_resistance   =   _field2_branch.closed_resistance;

        _torque_factor   = torque_multiplier * torque_factor * gear_ratio;
        _EMF_factor      =    EMF_multiplier * (-EMF_factor);
        _has_kickstarter = (motor_number & 1) != 0;

#if DEBUG
        _motor_number = motor_number;
#endif
    }

    public void simulate(bool rheostatic_braking, float wheel_RPM)
    {
        float armature_current = _armature_branch.current, field1_current = _field1_branch.current, field2_current = _field2_branch.current;
        float absolute_current = Mathf.Abs(armature_current);
        
        float magnetic_flux1 = field_flux(field1_current) * (1.0f - field_partitioning);
        float magnetic_flux2 = field_flux(field2_current) * (       field_partitioning);
        if (field1_current < 0.0f)
            magnetic_flux1 = -magnetic_flux1;
        if (field2_current < 0.0f)
            magnetic_flux2 = -magnetic_flux2;
        float magnetic_flux = magnetic_flux1 + magnetic_flux2;
        if (!rheostatic_braking || absolute_current >= kickstarter_off_minimum_current)
            _dynamic_brake_kickstarter_winding_on = false;
        else if (absolute_current < kickstarter_on_maximum_current)
            _dynamic_brake_kickstarter_winding_on = _has_kickstarter;
        if (_dynamic_brake_kickstarter_winding_on)
            magnetic_flux += kickstarter_winding_flux;
        if (_motor_number == 1)
            Main.diagnostics?.Value = magnetic_flux;
        
        float motor_RPM, back_EMF;
        if (wheel_RPM == 0.0f)
        { 
            motor_RPM          = back_EMF = 0.0f; 
            _last_voltage_drop = _armature_branch.voltage_drop;
        }
        else
        {
            motor_RPM             =       wheel_RPM * gear_ratio;
            float volts_per_weber =     _EMF_factor * motor_RPM;
            back_EMF              = volts_per_weber * magnetic_flux;
            float applied_voltage = _armature_branch.voltage_drop;
            float voltage_raise   = applied_voltage - _last_voltage_drop;
            _last_voltage_drop    = applied_voltage;

            float estimated_current   = (applied_voltage + back_EMF) / _armature_resistance;
            float max_amperage_change = Mathf.Abs((estimated_current - armature_current) / (volts_per_weber * 5.0f));
            float new_current         = Mathf.Clamp(estimated_current, armature_current - max_amperage_change, 
                                                                       armature_current + max_amperage_change);
            back_EMF          = new_current * _armature_resistance - (applied_voltage + 0.75f * voltage_raise);
            magnetic_flux     = back_EMF / volts_per_weber;
            if (magnetic_flux > max_flux)
            {
                back_EMF     *= max_flux / magnetic_flux;
                magnetic_flux = max_flux;
            }
            else if (magnetic_flux < -max_flux)
            {
                back_EMF     *= (-max_flux) / magnetic_flux;
                magnetic_flux =  -max_flux;
            }
        }
        _armature_branch.EMF = back_EMF;

        EMF           = back_EMF;
        RPM           = motor_RPM;
        load_current  = armature_current;
        field_current = field2_current;
        wheel_torque  =   _torque_factor  * armature_current *        magnetic_flux;
        heat_emission = armature_current  * armature_current * _armature_resistance 
                      +   field1_current  *   field1_current *   _field1_resistance
                      +   field2_current  *   field2_current *   _field2_resistance;
        
#if DEBUG
        print?.Invoke($"M{_motor_number} Ia={armature_current} I1={field1_current} I2={field2_current} E={back_EMF} Φ={magnetic_flux}");
#endif
    }
}
