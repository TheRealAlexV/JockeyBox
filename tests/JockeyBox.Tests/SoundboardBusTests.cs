using System.Threading.Tasks;
using JockeyBox.Audio.Graph;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The soundboard bus sums each voice from a scratch buffer that always starts
/// at 0 into a caller-supplied slice of the output block. The two offsets are
/// not interchangeable.
/// </summary>
public sealed class SoundboardBusTests
{
    private const int Rate = 48_000;

    [Fact]
    public async Task Bus_render_into_a_nonzero_offset_does_not_shift_the_source()
    {
        string wav = TestAudio.WriteConstantWav(0.5f, 1.0, Rate);
        using var bus = new SoundboardBus(Rate, 2);
        var voice = bus.GetOrAdd("pad", 2);
        await voice.LoadAsync(wav);
        voice.Play();

        const int frames = 96;
        const int offset = 256;
        var output = new float[offset + frames * 2];

        bus.Render(output, offset, frames);

        // The voice's samples start at 0 in the scratch buffer; the old 5-arg
        // AddScaled read src[offset + i] instead, which is silence past the
        // rendered samples, so the voice vanished from a sliced render.
        for (int i = offset; i < output.Length; i++)
            Assert.Equal(0.5f, output[i]);
        for (int i = 0; i < offset; i++)
            Assert.Equal(0f, output[i]);
    }
}
