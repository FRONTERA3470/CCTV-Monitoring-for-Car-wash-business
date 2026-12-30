using OpenCvSharp;

namespace CarWashMonitor.Services;

/// <summary>
/// Generates realistic synthetic car-wash bay CCTV frames so users can test
/// vehicle detection, photo capture, dwell timing, and scheduling immediately
/// before connecting real RTSP cameras.
/// </summary>
public sealed class DemoSceneRenderer
{
    private readonly int _seed;
    private readonly Random _rng;
    private readonly string _bayTitle;
    private readonly DateTime _started = DateTime.UtcNow;

    private readonly (string Type, Scalar Color, int W, int H)[] _fleet =
    [
        ("Car", new Scalar(220, 75, 55), 210, 125),
        ("Car", new Scalar(45, 165, 235), 220, 130),
        ("Truck", new Scalar(235, 235, 240), 250, 155),
        ("Car", new Scalar(50, 58, 72), 205, 120),
        ("Car", new Scalar(65, 185, 95), 215, 125),
        ("Motorcycle", new Scalar(235, 155, 45), 115, 110)
    ];

    private int _vehicleIndex;
    private double _cycleStartSec;
    private double _parkDurationSec;
    private int _width = 800;
    private int _height = 450;

    public DemoSceneRenderer(string bayTitle, int seedOffset)
    {
        _bayTitle = bayTitle;
        _seed = seedOffset;
        _rng = new Random(1000 + seedOffset * 137);
        _vehicleIndex = seedOffset % _fleet.Length;
        _cycleStartSec = seedOffset == 0 ? 5.0 : 8.0; // Empty bay warm-up, then stagger Bay 1 & Bay 2
        _parkDurationSec = 12 + _rng.Next(0, 6);
    }

    public Mat RenderFrame()
    {
        var frame = new Mat(_height, _width, MatType.CV_8UC3, new Scalar(56, 62, 68));

        // Draw tiled carwash concrete floor + bay stripes
        for (int y = 0; y < _height; y += 30)
            Cv2.Line(frame, new Point(0, y), new Point(_width, y), new Scalar(64, 70, 76), 1);

        // Side concrete walls (perspective-style)
        Cv2.Rectangle(frame, new Rect(0, 0, _width, 82), new Scalar(42, 48, 56), -1);
        Cv2.Rectangle(frame, new Rect(0, 0, 58, _height), new Scalar(48, 55, 64), -1);
        Cv2.Rectangle(frame, new Rect(_width - 58, 0, 58, _height), new Scalar(48, 55, 64), -1);

        // Wet water sheen band inside bay
        Cv2.Rectangle(frame, new Rect(110, 115, _width - 220, 275), new Scalar(68, 78, 86), -1);
        Cv2.Line(frame, new Point(110, 115), new Point(110, 390), new Scalar(210, 210, 60), 3);
        Cv2.Line(frame, new Point(_width - 110, 115), new Point(_width - 110, 390), new Scalar(210, 210, 60), 3);
        Cv2.Line(frame, new Point(110, 390), new Point(_width - 110, 390), new Scalar(210, 210, 60), 3);

        // Drain grate lines
        for (int x = 230; x <= _width - 230; x += 20)
            Cv2.Line(frame, new Point(x, 250), new Point(x, 330), new Scalar(50, 55, 60), 2);

        // Top signage
        Cv2.PutText(frame, $"{_bayTitle}  [DEMO FEED]", new Point(78, 56),
            HersheyFonts.HersheySimplex, 0.72, new Scalar(205, 220, 235), 2, LineTypes.AntiAlias);

        // Compute vehicle position along cycle: drive-in (2.5s) -> stand (_parkDurationSec) -> drive-out (2.5s) -> empty (4.5s)
        var elapsed = (DateTime.UtcNow - _started).TotalSeconds - _cycleStartSec;
        var enterDur = 2.5;
        var exitDur = 2.5;
        var emptyDur = 12.0;
        var totalCycle = enterDur + _parkDurationSec + exitDur + emptyDur;

        if (elapsed > totalCycle)
        {
            _cycleStartSec += totalCycle;
            elapsed = 0;
            _vehicleIndex = (_vehicleIndex + 1 + _rng.Next(0, 2)) % _fleet.Length;
            _parkDurationSec = 14 + _rng.Next(0, 10);
        }

        var v = _fleet[_vehicleIndex];
        double yTarget = 248;
        double centerX = _width / 2.0;
        double centerY = -999;

        if (elapsed >= 0 && elapsed < enterDur)
        {
            var t = EaseOutCubic(elapsed / enterDur);
            centerY = -v.H + t * (yTarget + v.H);
        }
        else if (elapsed >= enterDur && elapsed < enterDur + _parkDurationSec)
        {
            centerY = yTarget;
            // Subtle foam/spray shimmer during wash
            var sprayPhase = elapsed - enterDur;
            if (sprayPhase > 3 && sprayPhase < _parkDurationSec - 2)
            {
                var px = (int)(centerX + Math.Sin(sprayPhase * 3.1 + _seed) * (v.W * 0.45));
                var py = (int)(centerY + Math.Cos(sprayPhase * 2.4) * (v.H * 0.35));
                Cv2.Circle(frame, new Point(px, py), 18, new Scalar(220, 240, 250), 2);
                Cv2.Circle(frame, new Point(px + 12, py - 8), 8, new Scalar(245, 250, 255), -1);
            }
        }
        else if (elapsed >= enterDur + _parkDurationSec && elapsed < enterDur + _parkDurationSec + exitDur)
        {
            var t = (elapsed - enterDur - _parkDurationSec) / exitDur;
            centerY = yTarget + t * t * (_height + v.H - yTarget);
        }

        if (centerY > -v.H && centerY < _height + v.H)
        {
            DrawVehicle(frame, (int)centerX, (int)centerY, v.W, v.H, v.Color, v.Type);
        }

        return frame;
    }

    private static void DrawVehicle(Mat frame, int cx, int cy, int w, int h, Scalar bodyColor, string type)
    {
        var x = cx - w / 2;
        var y = cy - h / 2;

        // Ground shadow
        Cv2.Rectangle(frame, new Rect(x + 8, y + 10, w, h), new Scalar(30, 34, 38), -1);

        if (type == "Motorcycle")
        {
            Cv2.Rectangle(frame, new Rect(cx - 18, y, 36, h), new Scalar(30, 30, 34), -1);
            Cv2.Rectangle(frame, new Rect(cx - 26, y + 20, 52, h - 42), bodyColor, -1);
            Cv2.Line(frame, new Point(cx - 42, y + 22), new Point(cx + 42, y + 22), new Scalar(200, 205, 210), 6);
            return;
        }

        // Wheels
        var wheelColor = new Scalar(20, 22, 26);
        Cv2.Rectangle(frame, new Rect(x - 6, y + 14, 10, 28), wheelColor, -1);
        Cv2.Rectangle(frame, new Rect(x + w - 4, y + 14, 10, 28), wheelColor, -1);
        Cv2.Rectangle(frame, new Rect(x - 6, y + h - 42, 10, 28), wheelColor, -1);
        Cv2.Rectangle(frame, new Rect(x + w - 4, y + h - 42, 10, 28), wheelColor, -1);

        // Main body
        Cv2.Rectangle(frame, new Rect(x, y, w, h), bodyColor, -1);
        Cv2.Rectangle(frame, new Rect(x, y, w, h), new Scalar(240, 240, 245), 2);

        // Windshield & roof
        var roofPad = type == "Truck" ? 28 : 22;
        var glassColor = new Scalar(32, 48, 66);
        Cv2.Rectangle(frame, new Rect(x + 18, y + 18, w - 36, h - 44), glassColor, -1);
        var darkerBody = new Scalar(bodyColor.Val0 * 0.85, bodyColor.Val1 * 0.85, bodyColor.Val2 * 0.85);
        Cv2.Rectangle(frame, new Rect(x + roofPad, y + 36, w - roofPad * 2, h - 68), darkerBody, -1);

        // Headlights / taillights
        Cv2.Rectangle(frame, new Rect(x + 14, y + h - 8, 28, 6), new Scalar(215, 245, 255), -1);
        Cv2.Rectangle(frame, new Rect(x + w - 42, y + h - 8, 28, 6), new Scalar(215, 245, 255), -1);
        Cv2.Rectangle(frame, new Rect(x + 14, y + 2, 26, 5), new Scalar(40, 45, 220), -1);
        Cv2.Rectangle(frame, new Rect(x + w - 40, y + 2, 26, 5), new Scalar(40, 45, 220), -1);
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
}
