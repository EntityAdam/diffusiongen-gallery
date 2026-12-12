using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Vision.Validators;

internal static class VisionSettingsValidator
{
    public static VisionSettings ValidateAndNormalize(VisionSettings visionSettings)
    {
        if (visionSettings.Lanes.IsDefaultOrEmpty)
        {
            VisionService.Validate(visionSettings);
            return visionSettings;
        }

        var laneNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lane in visionSettings.Lanes)
        {
            if (string.IsNullOrWhiteSpace(lane.Name) || !laneNames.Add(lane.Name.Trim()))
                throw new InvalidOperationException("Each vision endpoint needs a unique name.");
            if (lane.MaxConcurrentRequests < 1)
                throw new InvalidOperationException($"The concurrent request limit for '{lane.Name}' must be at least 1.");
            VisionService.Validate(visionSettings.ForLane(lane));
        }
        return visionSettings.ForLane(visionSettings.Lanes[0]);
    }
}
