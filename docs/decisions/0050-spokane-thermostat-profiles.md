# 0050. Use ResStock thermostat profiles in Spokane

Date: 2026-12-13

## Context

The June 2021 reference run reached 554,128 kW during a cool afternoon on June 6.
Space heating accounted for 443,076 kW as the shared schedule changed at 17:00.
Avista peaked during the June 29 heat dome. The Spokane County ResStock baseline
contains only 22 of its 856 donor records with any daytime heating setback, and
379 carry no heating offset. The ResStock records already supply a separate base
setpoint, offset magnitude, and shifted offset period for heating and cooling.

## Decision

Build each Spokane home's hourly thermostat from its assigned ResStock donor.
Apply the published day and night windows, their integer-hour shifts, and the
weekend treatment in Tables 103 and 109. Temperatures are converted to Celsius in
the input pipeline. For a heating and cooling pair less than 1.1 °C apart, keep
its midpoint and spread the pair to 1.1 °C. This leaves room for the existing
1 °C controller hysteresis. The donor settings are sampled ResStock inputs and
approximate the assigned household's behavior.

Store the profiles in a shared table and one ordinal per household in version 4
of the city file. Version 3 files still use their existing archetype thermostat
schedules. The scenario epoch selects the weekday and the existing fixed schedule
offset selects the local hour. Undated runs use Monday as their UTC day zero.
The reference engine uses the same setpoints for choosing power and integrating
thermal state. Physical equipment, occupancy, and device tables keep their
existing configuration.

Run the same one-second validation cases and fixed acceptance thresholds after
the change. The historical comparison measures the revised Spokane reference
scenario and uses an Avista balancing area with a broader customer mix.

[ResStock Technical Reference, thermostat setpoints and offsets](https://nrel.github.io/ResStock.github.io/assets/trd/ResStock_Technical_Reference_Document_Final.pdf#page=137)
