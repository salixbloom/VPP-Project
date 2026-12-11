namespace Sim.Core.Devices;

/// <summary>
/// What a home battery is trying to do - <c>PLAN.md</c> 1.4's "modes: self-consumption, backup,
/// VPP dispatch".
/// <para>
/// The mode decides what the battery <i>asks</i> for; the physics in <see cref="Battery"/> decides
/// what it gets. Keeping those separate is what lets a VPP dispatch be clamped by the same limits
/// as any other request rather than being a privileged path - which is the property decision 0039's
/// step 4 depends on, since dispatch is applied before physics precisely so that physics can
/// override it.
/// </para>
/// </summary>
public enum BatteryMode
{
    /// <summary>
    /// Idle: no charge, no discharge. Not a <c>PLAN.md</c> mode but the obvious zero, and the
    /// behaviour a battery with no instruction must have rather than guessing.
    /// </summary>
    Idle = 0,

    /// <summary>
    /// Minimise what the home imports: charge from surplus on-site generation, discharge to cover
    /// the home's own load. The default behaviour of nearly every installed residential battery,
    /// and therefore the baseline a VPP has to beat.
    /// </summary>
    SelfConsumption = 1,

    /// <summary>
    /// Hold energy for an outage: charge to full if there is room, then sit. A battery in this mode
    /// is capacity the VPP cannot have, which is why the mode exists in the model rather than being
    /// assumed away - the share of homes in backup mode directly caps dispatchable fleet energy.
    /// </summary>
    Backup = 2,

    /// <summary>
    /// Follow an external power command from the VPP. Phase 3 owns deciding the command; 1.4 owns
    /// obeying it within the device's limits.
    /// </summary>
    VppDispatch = 3,
}
