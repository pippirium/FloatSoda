using System.Runtime.InteropServices;
using System.Text;

namespace FloatSoda.OVR.Overlay;

/// <summary>
/// <see cref="VROverlayFlags.MakeOverlaysInteractiveIfVisible"/> を使わずに、コントローラーレイとオーバーレイの
/// 交差を毎フレーム手動で計算しポインターイベントを生成します。
/// SteamVR の入力横取りが発生しないため、VRChat の AFK 判定を回避できます。
/// </summary>
/// <param name="intersection">The overlay intersection service used for ray casting.</param>
public sealed class ControllerPointerSystem(OverlayIntersection intersection)
{
    private static readonly uint ControllerStateSize = (uint)Marshal.SizeOf<VRControllerState_t>();

    private const float LaserPitchUpDegrees = 12f;
    private static readonly TimeSpan TipTransformRetryInterval = TimeSpan.FromSeconds(2);

    private readonly Dictionary<uint, TipTransformCacheEntry> _tipTransforms = [];
    private bool _wasPressed;

    /// <summary>
    /// 指定コントローラーのレイをオーバーレイに向けて交差判定を行い、
    /// ヒットした場合は UV 座標とフェーズを持つ <see cref="PointerData"/> を返します。
    /// ヒットしない場合は <see langword="null"/> を返します。
    /// </summary>
    /// <param name="device">The logical controller to poll.</param>
    /// <param name="trackingOrigin">The tracking universe used for the pose and intersection ray.</param>
    /// <returns>Pointer data for a hit, or <see langword="null"/> when the device is unavailable or the ray misses.</returns>
    public PointerData? Poll(
        TrackedDevice device,
        ETrackingUniverseOrigin trackingOrigin = ETrackingUniverseOrigin.TrackingUniverseStanding
    )
    {
        var deviceIndex = device.ResolveIndex();
        if (deviceIndex == OpenVR.k_unTrackedDeviceIndexInvalid)
        {
            _wasPressed = false;
            return null;
        }

        var poses = new TrackedDevicePose_t[deviceIndex + 1];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(trackingOrigin, 0f, poses);
        var pose = poses[deviceIndex];
        if (!pose.bPoseIsValid)
        {
            _wasPressed = false;
            return null;
        }

        if (intersection.GetTrackedDeviceIndex() == deviceIndex)
        {
            _wasPressed = false;
            return null;
        }

        var state = new VRControllerState_t();
        OpenVR.System.GetControllerState(deviceIndex, ref state, ControllerStateSize);

        var tipPose = GetTipTransform(deviceIndex, ref state);
        var ray = ControllerRayMath.Create(
            pose.mDeviceToAbsoluteTracking,
            tipPose,
            LaserPitchUpDegrees
        );

        var hit = intersection.TryIntersect(
            new IntersectionParams(ray.Origin, ray.Forward, trackingOrigin)
        );
        if (hit is null)
        {
            _wasPressed = false;
            return null;
        }

        var isPressed = (state.ulButtonPressed & TriggerMask) != 0;

        var change = (isPressed, _wasPressed) switch
        {
            (true, false) => PointerChange.Down,
            (false, true) => PointerChange.Up,
            _ => PointerChange.Hover,
        };
        _wasPressed = isPressed;

        return new PointerData(hit.Value.UV.X, hit.Value.UV.Y, change);
    }

    private HmdMatrix34_t? GetTipTransform(uint deviceIndex, ref VRControllerState_t state)
    {
        var now = DateTimeOffset.UtcNow;
        if (
            _tipTransforms.TryGetValue(deviceIndex, out var cached)
            && (cached.Transform.HasValue || now < cached.NextRetryUtc)
        )
        {
            return cached.Transform;
        }

        var transform = TryGetTipTransform(deviceIndex, ref state);
        _tipTransforms[deviceIndex] = new TipTransformCacheEntry(
            transform,
            transform.HasValue ? DateTimeOffset.MaxValue : now + TipTransformRetryInterval
        );
        return transform;
    }

    private static HmdMatrix34_t? TryGetTipTransform(uint deviceIndex, ref VRControllerState_t state)
    {
        var error = ETrackedPropertyError.TrackedProp_Success;
        var renderModel = new StringBuilder(512);
        OpenVR.System.GetStringTrackedDeviceProperty(
            deviceIndex,
            ETrackedDeviceProperty.Prop_RenderModelName_String,
            renderModel,
            (uint)renderModel.Capacity,
            ref error
        );
        if (error != ETrackedPropertyError.TrackedProp_Success || renderModel.Length == 0)
        {
            return null;
        }

        var mode = new RenderModel_ControllerMode_State_t();
        var componentState = new RenderModel_ComponentState_t();
        if (
            !OpenVR.RenderModels.GetComponentState(
                renderModel.ToString(),
                "tip",
                ref state,
                ref mode,
                ref componentState
            )
        )
        {
            return null;
        }

        return componentState.mTrackingToComponentLocal;
    }

    private sealed record TipTransformCacheEntry(HmdMatrix34_t? Transform, DateTimeOffset NextRetryUtc);

    private static readonly ulong TriggerMask = 1UL << (int)EVRButtonId.k_EButton_SteamVR_Trigger;
}
