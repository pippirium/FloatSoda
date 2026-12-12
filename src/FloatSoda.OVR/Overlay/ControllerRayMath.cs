using System.Numerics;

namespace FloatSoda.OVR.Overlay;

/// <summary>コントローラーレイの原点と方向。</summary>
/// <param name="Origin">追跡空間でのレイ原点。</param>
/// <param name="Forward">正規化されたレイ方向。</param>
internal readonly record struct ControllerRayPose(Vector3 Origin, Vector3 Forward);

/// <summary>OpenVR の列ベクトル行列規約でコントローラーレイを合成する計算。</summary>
internal static class ControllerRayMath
{
    /// <summary>
    /// コントローラー姿勢、tip コンポーネント、レーザーの仰角を合成し、レイの原点と方向を返します。
    /// </summary>
    /// <param name="controllerPose">OpenVR から取得したコントローラー姿勢。</param>
    /// <param name="tipPose">RenderModel の tip コンポーネント変換。取得できない場合は恒等変換として扱います。</param>
    /// <param name="laserPitchUpDegrees">レーザーを持ち上げる角度。</param>
    /// <returns>合成されたレイ。</returns>
    public static ControllerRayPose Create(
        HmdMatrix34_t controllerPose,
        HmdMatrix34_t? tipPose,
        float laserPitchUpDegrees
    )
    {
        var controllerMatrix = FromOpenVR(controllerPose);
        var tipMatrix = tipPose.HasValue ? FromOpenVR(tipPose.Value) : Matrix4x4.Identity;
        var tiltMatrix = CreateLaserTilt(laserPitchUpDegrees);
        var rayMatrix = controllerMatrix * tipMatrix * tiltMatrix;

        var origin = new Vector3(rayMatrix.M14, rayMatrix.M24, rayMatrix.M34);
        var forward = Vector3.Normalize(new Vector3(-rayMatrix.M13, -rayMatrix.M23, -rayMatrix.M33));
        return new ControllerRayPose(origin, forward);
    }

    /// <summary>OpenVR の3x4行列を、並行移動を第4列へ持つ生の4x4行列として保持します。</summary>
    private static Matrix4x4 FromOpenVR(HmdMatrix34_t matrix) =>
        new(
            matrix.m0,
            matrix.m1,
            matrix.m2,
            matrix.m3,
            matrix.m4,
            matrix.m5,
            matrix.m6,
            matrix.m7,
            matrix.m8,
            matrix.m9,
            matrix.m10,
            matrix.m11,
            0,
            0,
            0,
            1
        );

    private static Matrix4x4 CreateLaserTilt(float degrees)
    {
        var radians = degrees * MathF.PI / 180f;
        var sin = MathF.Sin(radians);
        var cos = MathF.Cos(radians);
        return new Matrix4x4(
            1,
            0,
            0,
            0,
            0,
            cos,
            -sin,
            0,
            0,
            sin,
            cos,
            0,
            0,
            0,
            0,
            1
        );
    }
}
