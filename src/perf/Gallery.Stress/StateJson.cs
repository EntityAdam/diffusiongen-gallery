using System.Text.Json.Serialization;

namespace Gallery.Stress;

[JsonSerializable(typeof(BuildState))]
[JsonSerializable(typeof(List<StressResources.Resource>))]
[JsonSerializable(typeof(SimulateCatalogCommand.SimulationState))]
internal partial class StateJson : JsonSerializerContext;
