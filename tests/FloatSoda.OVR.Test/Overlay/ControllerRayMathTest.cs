using System.Numerics;
using FloatSoda.OVR.Overlay;

namespace FloatSoda.OVR.Test.Overlay;

public class ControllerRayMathTest
{
    [Fact]
    public void Create_tipがない場合はコントローラー姿勢へレーザー仰角だけを適用する()
    {
        var ray = ControllerRayMath.Create(HmdIdentity(), null, 12f);

        AssertVector(new Vector3(0, 0, 0), ray.Origin);
        var radians = 12f * MathF.PI / 180f;
        AssertVector(new Vector3(0, MathF.Sin(radians), -MathF.Cos(radians)), ray.Forward);
    }

    [Fact]
    public void Create_controllerとtipの並行移動を合成する()
    {
        var controller = HmdTranslation(10, 20, 30);
        var tip = HmdTranslation(1, 2, 3);

        var ray = ControllerRayMath.Create(controller, tip, 0f);

        AssertVector(new Vector3(11, 22, 33), ray.Origin);
        AssertVector(new Vector3(0, 0, -1), ray.Forward);
    }

    [Fact]
    public void Create_controller回転をtipの並行移動へ適用する()
    {
        var controller = new HmdMatrix34_t
        {
            m0 = 0,
            m1 = -1,
            m2 = 0,
            m3 = 10,
            m4 = 1,
            m5 = 0,
            m6 = 0,
            m7 = 0,
            m8 = 0,
            m9 = 0,
            m10 = 1,
            m11 = 0,
        };
        var tip = HmdTranslation(1, 0, 0);

        var ray = ControllerRayMath.Create(controller, tip, 0f);

        AssertVector(new Vector3(10, 1, 0), ray.Origin);
        AssertVector(new Vector3(0, 0, -1), ray.Forward);
    }

    [Fact]
    public void Create_Questの実測tipへレーザー仰角を合成する()
    {
        var tip = new HmdMatrix34_t
        {
            m0 = 1,
            m1 = 0,
            m2 = 0,
            m3 = -0.0167f,
            m4 = 0,
            m5 = 0.7944f,
            m6 = 0.6074f,
            m7 = -0.0252f,
            m8 = 0,
            m9 = -0.6074f,
            m10 = 0.7944f,
            m11 = 0.0247f,
        };

        var ray = ControllerRayMath.Create(HmdIdentity(), tip, 12f);

        AssertVector(new Vector3(-0.0167f, -0.0252f, 0.0247f), ray.Origin);
        AssertVector(new Vector3(0, -0.4289618f, -0.9033260f), ray.Forward);
    }

    private static HmdMatrix34_t HmdIdentity()
    {
        var matrix = new HmdMatrix34_t();
        matrix.m0 = 1;
        matrix.m5 = 1;
        matrix.m10 = 1;
        return matrix;
    }

    private static HmdMatrix34_t HmdTranslation(float x, float y, float z)
    {
        var matrix = HmdIdentity();
        matrix.m3 = x;
        matrix.m7 = y;
        matrix.m11 = z;
        return matrix;
    }

    private static void AssertVector(Vector3 expected, Vector3 actual)
    {
        const float tolerance = 0.0001f;
        Assert.True(
            MathF.Abs(expected.X - actual.X) < tolerance
                && MathF.Abs(expected.Y - actual.Y) < tolerance
                && MathF.Abs(expected.Z - actual.Z) < tolerance,
            $"expected={expected} actual={actual}"
        );
    }
}
