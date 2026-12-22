using System.Numerics;

namespace Scu.Assets;

/// <summary>
/// UE4 변환 계산. UE와 System.Numerics 모두 행 벡터(v * M) 규약이라 행렬을 그대로 곱한다.
/// 월드 = 로컬 * 부모월드, 액터 변환 = Scale * Rotation * Translation.
/// </summary>
public static class UeMath {
    public readonly record struct Pose(double X, double Y, double Z, double Pitch, double Yaw, double Roll, double SX, double SY, double SZ);

    /// <summary>FRotationMatrix: 행 0/1/2 = 로컬 X/Y/Z 축</summary>
    public static Matrix4x4 Rotation(double pitch, double yaw, double roll) {
        const double d = Math.PI / 180.0;
        double sp = Math.Sin(pitch * d), cp = Math.Cos(pitch * d), sy = Math.Sin(yaw * d), cy = Math.Cos(yaw * d), sr = Math.Sin(roll * d), cr = Math.Cos(roll * d);
        return new Matrix4x4(
            (float)(cp * cy), (float)(cp * sy), (float)sp, 0,
            (float)(sr * sp * cy - cr * sy), (float)(sr * sp * sy + cr * cy), (float)(-sr * cp), 0,
            (float)(-(cr * sp * cy + sr * sy)), (float)(cy * sr - cr * sp * sy), (float)(cr * cp), 0,
            0, 0, 0, 1);
    }

    public static Matrix4x4 Compose(double x, double y, double z, double pitch, double yaw, double roll, double sx = 1, double sy = 1, double sz = 1) {
        var m = Matrix4x4.CreateScale((float)sx, (float)sy, (float)sz) * Rotation(pitch, yaw, roll);
        m.M41 = (float)x; m.M42 = (float)y; m.M43 = (float)z;
        return m;
    }

    /// <summary>FMatrix::Rotator와 같은 식(축 길이로 나눠 크기를 뺀다)</summary>
    public static Pose Decompose(Matrix4x4 m) {
        var ax = new Vector3(m.M11, m.M12, m.M13);
        var ay = new Vector3(m.M21, m.M22, m.M23);
        var az = new Vector3(m.M31, m.M32, m.M33);
        double sx = ax.Length(), sy = ay.Length(), sz = az.Length();
        // 거울(음수 크기): 행렬식이 음수면 Z 크기를 음수로 본다
        if (Vector3.Dot(Vector3.Cross(ax, ay), az) < 0) sz = -sz;
        var x = ax / (float)sx; var y = ay / (float)sy; var z = az / (float)sz;
        const double r = 180.0 / Math.PI;
        double pitch = Math.Atan2(x.Z, Math.Sqrt(x.X * x.X + x.Y * x.Y)) * r;
        double yaw = Math.Atan2(x.Y, x.X) * r;
        var syAxis = Rotation(pitch, yaw, 0);
        var sya = new Vector3(syAxis.M21, syAxis.M22, syAxis.M23);
        double roll = Math.Atan2(Vector3.Dot(z, sya), Vector3.Dot(y, sya)) * r;
        return new Pose(m.M41, m.M42, m.M43, pitch, yaw, roll, sx, sy, sz);
    }

    public static double Round2(double v) => Math.Round(v * 100.0) / 100.0;
}
