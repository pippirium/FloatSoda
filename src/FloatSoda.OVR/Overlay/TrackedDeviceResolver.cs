namespace FloatSoda.OVR.Overlay;

/// <summary>Resolves logical tracked-device roles to their current OpenVR device indices.</summary>
public static class TrackedDeviceResolver
{
    /// <summary>Gets the current OpenVR index for <paramref name="device"/>.</summary>
    /// <param name="device">The logical device role to resolve.</param>
    /// <returns>The tracked-device index, or <see cref="OpenVR.k_unTrackedDeviceIndexInvalid"/> when no matching device is connected.</returns>
    public static uint ResolveIndex(this TrackedDevice device) =>
        device switch
        {
            TrackedDevice.HMD => OpenVR.k_unTrackedDeviceIndex_Hmd,
            TrackedDevice.LeftController => ResolveControllerIndex(ETrackedControllerRole.LeftHand),
            TrackedDevice.RightController => ResolveControllerIndex(ETrackedControllerRole.RightHand),
            _ => OpenVR.k_unTrackedDeviceIndexInvalid,
        };

    private static uint ResolveControllerIndex(ETrackedControllerRole role)
    {
        var index = OpenVR.System.GetTrackedDeviceIndexForControllerRole(role);
        if (index != OpenVR.k_unTrackedDeviceIndexInvalid)
            return index;

        // Quest Link では controller が接続・トラッキング済みでも role だけ未確定になることがある。
        // この間も ControllerRoleHint には左右が入っているため、正式な role が割り当てられるまでの
        // fallback として使う。
        for (uint deviceIndex = 0; deviceIndex < OpenVR.k_unMaxTrackedDeviceCount; deviceIndex++)
        {
            if (OpenVR.System.GetTrackedDeviceClass(deviceIndex) != ETrackedDeviceClass.Controller)
                continue;

            var error = ETrackedPropertyError.TrackedProp_Success;
            var hint = OpenVR.System.GetInt32TrackedDeviceProperty(
                deviceIndex,
                ETrackedDeviceProperty.Prop_ControllerRoleHint_Int32,
                ref error
            );
            if (error == ETrackedPropertyError.TrackedProp_Success && (ETrackedControllerRole)hint == role)
                return deviceIndex;
        }

        return OpenVR.k_unTrackedDeviceIndexInvalid;
    }
}

/// <summary>Identifies a tracked device by its logical role rather than a transient OpenVR index.</summary>
public enum TrackedDevice
{
    /// <summary>The controller currently assigned to the left hand.</summary>
    LeftController,

    /// <summary>The controller currently assigned to the right hand.</summary>
    RightController,

    /// <summary>The head-mounted display.</summary>
    HMD,
}
