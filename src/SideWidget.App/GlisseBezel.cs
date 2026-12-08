using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX;

namespace SideWidget.App;

internal static class GlisseBezel
{
    static readonly float[] Profile = CreateProfile();
    public const float MaximumDisplacement = 72;

    public static CanvasBitmap CreateMap(CanvasDevice device, int width, int height, float scale, int refraction, int fishEye)
    {
        var halfWidth = width / 2f;
        var halfHeight = height / 2f;
        var depth = Math.Min(28 * scale, Math.Min(halfWidth, halfHeight) * .48f);
        var bottomRadius = Math.Min(24 * scale, halfHeight);
        var bend = Math.Min(refraction * .24f * scale, 36);
        var faceAmplitude = Math.Min(bend * .8f, Math.Min(halfWidth, halfHeight) * .15f);
        var mapWidth = (width + 1) / 2;
        var mapHeight = (height + 1) / 2;
        var pixels = new Half[checked(mapWidth * mapHeight * 4)];
        var across = new float[mapWidth];
        for (var column = 0; column < mapWidth; column++)
            across[column] = MathF.Sin(MathF.PI * (2 * (column + .5f) / mapWidth - 1));

        for (var row = 0; row < mapHeight; row++)
        {
            var y = (row + .5f) * height / mapHeight - halfHeight;
            var v = y / halfHeight;
            var down = MathF.Sin(MathF.PI * v);
            var radius = y > 0 ? bottomRadius : 0;
            var normalRadius = Math.Max(radius, depth);
            for (var column = 0; column < mapWidth; column++)
            {
                var index = (row * mapWidth + column) * 4;
                var x = (column + .5f) * width / mapWidth - halfWidth;
                var u = x / halfWidth;
                var ax = Math.Abs(x) - halfWidth;
                var ay = Math.Abs(y) - halfHeight;
                var distance = EdgeDistance(ax, ay, radius);
                var nx = 0f;
                var ny = 0f;

                if (distance < 0 && distance > -depth)
                {
                    var qx = Math.Max(0, ax + normalRadius);
                    var qy = Math.Max(0, ay + normalRadius);
                    var length = MathF.Sqrt(qx * qx + qy * qy);
                    var position = -distance / depth * (Profile.Length - 1);
                    var lower = Math.Min(Profile.Length - 2, (int)position);
                    var strength = Profile[lower] + (Profile[lower + 1] - Profile[lower]) * (position - lower);
                    if (length > 0)
                    {
                        nx = Math.Sign(x) * qx / length * strength;
                        ny = Math.Sign(y) * qy / length * strength;
                    }
                }

                var inside = Math.Clamp(-distance / depth, 0, 1);
                var faceWeight = inside * inside * (3 - 2 * inside);

                // Opposite bends on either side leave the center fixed, with no global scaling.
                var dx = -bend * nx + faceAmplitude * down * (1 - u * u) * faceWeight;
                var dy = -bend * ny - faceAmplitude * across[column] * (1 - v * v) * faceWeight;
                // The fisheye falls to zero at the ellipse, leaving the edge of the view fixed.
                var radial = Math.Max(0, 1 - u * u - v * v);
                var fisheyePull = fishEye * .0038f * radial * radial;
                dx -= x * fisheyePull;
                dy -= y * fisheyePull;
                pixels[index] = Encode(dx);
                pixels[index + 1] = Encode(dy);
                pixels[index + 3] = (Half)1;
            }
        }

        return CanvasBitmap.CreateFromBytes(device, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray(),
            mapWidth, mapHeight, DirectXPixelFormat.R16G16B16A16Float, 96, CanvasAlphaMode.Premultiplied);

        static Half Encode(float offset) =>
            (Half)(.5f + .5f * Math.Clamp(offset / MaximumDisplacement, -1, 1));
    }

    public static CanvasBitmap CreateDispersionMap(CanvasDevice device, int width, int height, float scale)
    {
        var halfWidth = width / 2f;
        var halfHeight = height / 2f;
        var bottomRadius = Math.Min(24 * scale, halfHeight);
        var margin = Math.Min(5 * scale, Math.Min(halfWidth, halfHeight) / 4);
        var fade = Math.Min(20 * scale, Math.Min(halfWidth, halfHeight) - margin);
        var mapWidth = (width + 1) / 2;
        var mapHeight = (height + 1) / 2;
        var pixels = new Half[checked(mapWidth * mapHeight * 4)];
        for (var row = 0; row < mapHeight; row++)
        {
            var y = (row + .5f) * height / mapHeight - halfHeight;
            var ay = Math.Abs(y) - halfHeight;
            var radius = y > 0 ? bottomRadius : 0;
            for (var column = 0; column < mapWidth; column++)
            {
                var x = (column + .5f) * width / mapWidth - halfWidth;
                var distance = EdgeDistance(Math.Abs(x) - halfWidth, ay, radius);
                var inside = Math.Clamp((-distance - margin) / fade, 0, 1);
                var shift = .5f * inside * inside * (3 - 2 * inside);
                var index = (row * mapWidth + column) * 4;
                pixels[index] = (Half)(.5f + shift);
                pixels[index + 1] = (Half).5f;
                pixels[index + 2] = (Half)(.5f - shift);
                pixels[index + 3] = (Half)1;
            }
        }

        return CanvasBitmap.CreateFromBytes(device, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray(),
            mapWidth, mapHeight, DirectXPixelFormat.R16G16B16A16Float, 96, CanvasAlphaMode.Premultiplied);
    }

    static float EdgeDistance(float x, float y, float radius)
    {
        var distance = Math.Max(x, y);
        if (radius <= 0 || distance <= -radius) return distance;
        var qx = Math.Max(0, x + radius);
        var qy = Math.Max(0, y + radius);
        return MathF.Sqrt(qx * qx + qy * qy) - radius;
    }

    // Glisse's squircle bevel from src/internal/lens.ts, MIT, copyright 2026 Kelvin Zhang.
    static float[] CreateProfile()
    {
        var samples = new float[256];
        var maximum = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var t = Math.Max(.004, i / (double)(samples.Length - 1));
            var surface = Math.Pow(1 - Math.Pow(1 - t, 4), .25);
            var incident = Math.Atan(Math.Pow((1 - t) / surface, 3));
            var refracted = Math.Asin(Math.Sin(incident) / 1.5);
            samples[i] = (float)(Math.Tan(incident - refracted) * (.6 + surface));
            maximum = Math.Max(maximum, samples[i]);
        }
        for (var i = 0; i < samples.Length; i++) samples[i] /= maximum;
        return samples;
    }
}
