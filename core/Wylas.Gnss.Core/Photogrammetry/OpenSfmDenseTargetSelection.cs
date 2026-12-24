namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmDenseTargetOutcome
{
    Fixed,
    EstimatedToMeetTarget,
    FinestEstimatedDetail,
    NativeRasterRequested,
    EstimateUnavailable
}

/// <summary>Planning evidence recorded with an adaptive dense run's effective settings.</summary>
public sealed record OpenSfmDenseTargetEvidence(int SavedImageSize, double? TargetSpacingMetres,
    double? EstimatedNativeSpacingMetres, OpenSfmDenseDetailBasis? Basis, OpenSfmDenseTargetOutcome Outcome,
    string? ReferenceRasterRevision,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    OpenSfmDenseResolution? SavedSourceResolution = null);

/// <summary>A dense image limit chosen from planning estimates for a requested raster spacing.</summary>
public sealed record OpenSfmDenseTargetSelection(OpenSfmDenseSettings Settings, double? TargetSpacingMetres,
    OpenSfmDenseDetailEstimate? Estimate, OpenSfmDenseTargetOutcome Outcome)
{
    public int EffectiveImageSize => Estimate?.EffectiveImageSize ?? Settings.EffectiveMaximumImageSize;

    public static OpenSfmDenseTargetSelection Choose(OpenSfmDenseSettings dense, OpenSfmProductSettings raster,
        OpenSfmDenseDetailPlanning? planning)
    {
        ArgumentNullException.ThrowIfNull(dense);
        ArgumentNullException.ThrowIfNull(raster);

        double? target = (raster.PixelSizeMetres, raster.GsdMultiplier) switch
        {
            (double spacing, null) => spacing,
            (null, double multiplier) => planning?.PhotoGsdMetres * multiplier,
            _ => null
        };
        if (target is double proposed && (!double.IsFinite(proposed) || proposed <= 0))
            target = null;

        int? gpuCap = dense.Resources?.MaximumGpuImageDimension;
        if (!dense.MatchOrthoTarget)
            return Saved(OpenSfmDenseTargetOutcome.Fixed);
        if (raster is { PixelSizeMetres: null, GsdMultiplier: null })
            return Saved(OpenSfmDenseTargetOutcome.NativeRasterRequested);
        if (planning is null || target is not double requested)
            return Saved(OpenSfmDenseTargetOutcome.EstimateUnavailable);

        IEnumerable<(OpenSfmDenseSettings Settings, OpenSfmDenseDetailEstimate? Estimate)> candidates = dense.SourceResolution.HasValue
            ? Enum.GetValues<OpenSfmDenseResolution>().Select(preset =>
                (dense with { SourceResolution = preset }, planning.EvaluateRelative(preset, gpuCap)))
            : OpenSfmDenseDetailPlanning.Presets.Select(preset =>
                (dense with { MaximumImageSize = preset.MaximumImageSize }, (OpenSfmDenseDetailEstimate?)planning.Evaluate(preset.MaximumImageSize, gpuCap)));
        (OpenSfmDenseSettings Settings, OpenSfmDenseDetailEstimate Estimate)? finest = null;
        foreach (var (settings, estimate) in candidates)
        {
            if (estimate?.EstimatedNativeSpacingMetres is not double spacing)
                continue;
            if (spacing <= requested * (1 + 1e-9))
                return Decision(settings, estimate, OpenSfmDenseTargetOutcome.EstimatedToMeetTarget);
            if (finest?.Estimate.EstimatedNativeSpacingMetres is not double best || spacing < best)
                finest = (settings, estimate);
        }

        return finest is { } bestChoice
            ? Decision(bestChoice.Settings, bestChoice.Estimate, OpenSfmDenseTargetOutcome.FinestEstimatedDetail)
            : Saved(OpenSfmDenseTargetOutcome.EstimateUnavailable);

        OpenSfmDenseTargetSelection Saved(OpenSfmDenseTargetOutcome outcome) =>
            Decision(dense, dense.SourceResolution is { } preset ? planning?.EvaluateRelative(preset, gpuCap) :
                planning?.Evaluate(dense.MaximumImageSize, gpuCap), outcome);

        OpenSfmDenseTargetSelection Decision(OpenSfmDenseSettings settings, OpenSfmDenseDetailEstimate? estimate,
            OpenSfmDenseTargetOutcome outcome)
        {
            if (dense.MatchOrthoTarget)
                settings = settings with
                {
                    OrthoTargetEvidence = new(dense.MaximumImageSize, target, estimate?.EstimatedNativeSpacingMetres,
                        estimate?.Basis, outcome, dense.SourceResolution.HasValue ? null : planning?.ReferenceRasterRevision,
                        dense.SourceResolution)
                };
            return new(settings, target, estimate, outcome);
        }
    }
}
