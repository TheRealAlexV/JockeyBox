namespace JockeyBox.Dsp.Tests;

/// <summary>
/// The catalogue is the contract between what the API advertises and what the write path can
/// actually change. Every entry must resolve to one field, read it and write it without
/// touching its neighbours.
/// </summary>
public class StripCatalogueTests
{
    [Fact]
    public void Ids_are_unique_and_match_the_router_surface()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ParamDef def in StripCatalogue.All)
        {
            Assert.True(seen.Add(def.Name), $"duplicate parameter id '{def.Name}'");
        }

        Assert.Equal(48, StripCatalogue.All.Count);
    }

    [Fact]
    public void Find_resolves_every_catalogue_id_and_the_gain_alias()
    {
        foreach (ParamDef def in StripCatalogue.All)
        {
            Assert.Same(def, StripCatalogue.Find(def.Name));
            Assert.Same(def, StripCatalogue.Find(def.Name.ToUpperInvariant()));
        }

        Assert.Same(StripCatalogue.Find("eq.band3"), StripCatalogue.Find("eq.band3.gain"));
        Assert.Null(StripCatalogue.Find("no.such.parameter"));
    }

    [Fact]
    public void Read_and_write_round_trip_every_field()
    {
        StripParameters parameters = StripParameters.Neutral;

        foreach (ParamDef def in StripCatalogue.All)
        {
            // Choose a target that differs from the field's current value: denoise.mix
            // defaults to 1, so writing 1 would prove nothing.
            double current = def.Get(parameters);
            double target = def.Kind == ControlKind.Toggle
                ? (current > 0.5 ? 0 : 1)
                : (current == def.Min ? def.Max : def.Min);

            StripParameters written = StripCatalogue.Write(def.Name, parameters, target);
            Assert.True(written != parameters, $"'{def.Name}' did not change the record");
            Assert.True(target == StripCatalogue.Read(def.Name, written),
                $"'{def.Name}' read back {StripCatalogue.Read(def.Name, written)} instead of {target}");
        }
    }

    [Fact]
    public void Writing_one_field_leaves_the_rest_alone()
    {
        StripParameters before = StripParameters.Neutral;

        StripParameters after = StripCatalogue.Write("eq.band0", before, 6);

        Assert.Equal(6, after.Eq.Gain31Db);
        Assert.Equal(before.Eq.Gain63Db, after.Eq.Gain63Db);
        Assert.Equal(before.HighPass.FrequencyHz, after.HighPass.FrequencyHz);
        Assert.Equal(before.Gate.ThresholdDb, after.Gate.ThresholdDb);
    }

    [Fact]
    public void Unknown_id_is_refused_not_silently_ignored()
    {
        Assert.Throws<ArgumentException>(() => StripCatalogue.Read("no.such.parameter", StripParameters.Neutral));
        Assert.Throws<ArgumentException>(() =>
            StripCatalogue.Write("no.such.parameter", StripParameters.Neutral, 1));
    }
}
