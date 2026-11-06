namespace Mmorpg.Terra.Params;

/// <summary>
/// One editable parameter as the editor shows it. <c>Path</c> is the snake_case JSON path into <see cref="WorldParams"/>,
/// dot-separated for nested layers (<c>continent.land_fraction</c>). <c>Kind</c>: <c>choice</c>, <c>number</c>, <c>int</c>, <c>bool</c>.
/// </summary>
public sealed record ParamField(
    string Layer,
    string Path,
    string Label,
    string Kind,
    double Min,
    double Max,
    double Step,
    double Default,
    double[] Choices = null);

/// <summary>The parameter schema served by <c>GET /api/params/schema</c>: the editor builds its panels from it.</summary>
public static class ParamSchema
{
    public static ParamField[] All()
    {
        var d = new WorldParams();
        ContinentParams c = d.Continent;
        return
        [
            new ParamField("world", "size_m", "Continent size (m)", "choice", 256, 65536, 0, d.SizeM, [2048, 4096, 8192, 16384, 32768, 65536]),
            new ParamField("world", "spacing_m", "Facet size (m)", "choice", 0.5, 64, 0, d.SpacingM, [2, 4, 8]),
            new ParamField("world", "cells_per_chunk", "Cells per chunk", "choice", 8, 256, 0, d.CellsPerChunk, [32, 64, 128]),
            new ParamField("continent", "continent.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("continent", "continent.land_fraction", "Land fraction", "number", 0.05, 1, 0.01, c.LandFraction),
            new ParamField("continent", "continent.coast_wavelength_m", "Coast wavelength", "number", 500, 20000, 100, c.CoastWavelengthM),
            new ParamField("continent", "continent.coast_warp_m", "Coast warp", "number", 0, 5000, 50, c.CoastWarpM),
            new ParamField("continent", "continent.falloff_start", "Falloff start", "number", 0, 1, 0.01, c.FalloffStart),
            new ParamField("continent", "continent.ranges", "Ranges", "int", 0, 12, 1, c.Ranges),
            new ParamField("continent", "continent.range_length_m", "Range length", "number", 500, 30000, 100, c.RangeLengthM),
            new ParamField("continent", "continent.range_width_m", "Range width", "number", 200, 8000, 50, c.RangeWidthM),
            new ParamField("continent", "continent.mountain_height_m", "Mountain height", "number", 0, 3000, 10, c.MountainHeightM),
            new ParamField("continent", "continent.hills_height_m", "Hills height", "number", 0, 500, 5, c.HillsHeightM),
            new ParamField("continent", "continent.hills_wavelength_m", "Hills wavelength", "number", 200, 10000, 50, c.HillsWavelengthM),
            new ParamField("continent", "continent.sea_depth_m", "Sea depth", "number", 1, 500, 1, c.SeaDepthM),
            new ParamField("continent", "continent.detail_amplitude_m", "Facet detail amp.", "number", 0, 20, 0.25, c.DetailAmplitudeM),
            new ParamField("continent", "continent.detail_wavelength_m", "Facet detail wl.", "number", 4, 400, 1, c.DetailWavelengthM),
            new ParamField("continent", "continent.falloff_strength", "Round-ness", "number", 0, 3, 0.05, c.FalloffStrength),
            new ParamField("continent", "continent.shape_amplitude", "Shape amp.", "number", 0, 2, 0.05, c.ShapeAmplitude),
            new ParamField("continent", "continent.shape_wavelength_m", "Shape wavelength", "number", 2000, 60000, 500, c.ShapeWavelengthM),
            new ParamField("climate", "climate.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("climate", "climate.north_temp_c", "North temp (°C)", "number", -40, 40, 0.5, d.Climate.NorthTempC),
            new ParamField("climate", "climate.south_temp_c", "South temp (°C)", "number", -40, 45, 0.5, d.Climate.SouthTempC),
            new ParamField("climate", "climate.lapse_rate_c_per_km", "Lapse (°C/km)", "number", 0, 15, 0.1, d.Climate.LapseRateCPerKm),
            new ParamField("climate", "climate.wind", "Wind from", "choice", 0, 3, 1, 0, [0, 1, 2, 3]),
            new ParamField("climate", "climate.rain_per_km", "Rain /km", "number", 0.001, 0.5, 0.005, d.Climate.RainPerKm),
            new ParamField("climate", "climate.uplift_rain_per100_m", "Uplift rain", "number", 0, 3, 0.05, d.Climate.UpliftRainPer100M),
            new ParamField("biome", "biome.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("biome", "biome.dither_temp_c", "Dither temp", "number", 0, 10, 0.1, d.Biome.DitherTempC),
            new ParamField("biome", "biome.dither_moisture", "Dither moisture", "number", 0, 0.5, 0.01, d.Biome.DitherMoisture),
            new ParamField("biome", "biome.dither_wavelength_m", "Dither wavelength", "number", 4, 400, 1, d.Biome.DitherWavelengthM),
            new ParamField("biome", "biome.alpine_height_m", "Alpine from (m)", "number", 0, 3000, 10, d.Biome.AlpineHeightM),
            new ParamField("water", "water.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("water", "water.lake_min_depth_m", "Lake min depth", "number", 0, 50, 0.5, d.Water.LakeMinDepthM),
            new ParamField("water", "water.lake_min_cells", "Lake min cells", "int", 1, 1000, 1, d.Water.LakeMinCells),
            new ParamField("water", "water.river_min_area_km2", "River from (km²)", "number", 0.1, 100, 0.1, d.Water.RiverMinAreaKm2),
            new ParamField("water", "water.river_width_per_sqrt_km2_m", "River width k", "number", 0, 20, 0.1, d.Water.RiverWidthPerSqrtKm2M),
            new ParamField("water", "water.bank_width_m", "Bank width", "number", 0, 50, 0.5, d.Water.BankWidthM),
            new ParamField("poi", "poi.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("poi", "poi.town.count_per16_km", "Towns /16 km", "int", 0, 64, 1, d.Poi.Town.CountPer16Km),
            new ParamField("poi", "poi.town.min_spacing_m", "Town spacing", "number", 200, 10000, 50, d.Poi.Town.MinSpacingM),
            new ParamField("poi", "poi.fortress.count_per16_km", "Fortresses /16 km", "int", 0, 32, 1, d.Poi.Fortress.CountPer16Km),
            new ParamField("poi", "poi.lair.count_per16_km", "Lairs /16 km", "int", 0, 128, 1, d.Poi.Lair.CountPer16Km),
            new ParamField("poi", "poi.ruin.count_per16_km", "Ruins /16 km", "int", 0, 128, 1, d.Poi.Ruin.CountPer16Km),
            new ParamField("road", "road.enabled", "Enabled", "bool", 0, 1, 1, 1),
            new ParamField("road", "road.max_grade", "Max grade", "number", 0.02, 0.4, 0.01, d.Road.MaxGrade),
            new ParamField("road", "road.grade_penalty", "Grade penalty", "number", 0, 50, 0.5, d.Road.GradePenalty),
            new ParamField("road", "road.extra_edge_fraction", "Loops", "number", 0, 1, 0.05, d.Road.ExtraEdgeFraction),
            new ParamField("road", "road.width_m", "Width", "number", 2, 20, 0.5, d.Road.WidthM),
        ];
    }
}
