using System.Drawing;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FotoStapel;

internal sealed class OrientationService : IDisposable
{
    private const int Side = 384;
    private static readonly float[] Means = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Scale = [0.229f, 0.224f, 0.225f];
    private readonly Lazy<InferenceSession> _model = new(() =>
    {
        using var options = new SessionOptions { IntraOpNumThreads = 4 };
        return new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "orientation-v2.onnx"), options);
    });

    public (int Angle, double Score) Read(string path)
    {
        using var original = BitmapTools.Load(path, out _);
        using var scaled = BitmapTools.Resize(original, new Size(Side + 32, Side + 32));
        using var inside = scaled.Clone(new Rectangle(16, 16, Side, Side), scaled.PixelFormat);
        var pixels = BitmapTools.ReadBgr(inside);
        const int plane = Side * Side;
        var values = new float[3 * plane];
        for (int index = 0; index < plane; index++)
            for (int channel = 0; channel < 3; channel++)
                values[channel * plane + index] = (pixels[index * 3 + 2 - channel] / 255f - Means[channel]) / Scale[channel];
        var model = _model.Value;
        var tensor = new DenseTensor<float>(values, [1, 3, Side, Side]);
        using var outputs = model.Run([NamedOnnxValue.CreateFromTensor(model.InputNames[0], tensor)]);
        var scores = outputs.First().AsEnumerable<float>().ToArray();
        int max = Array.IndexOf(scores, scores.Max());
        double score = 1.0 / scores.Sum(value => Math.Exp(value - scores[max]));
        return (max * 90, score);
    }

    public void Dispose()
    {
        if (_model.IsValueCreated) _model.Value.Dispose();
    }
}
