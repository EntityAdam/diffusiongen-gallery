using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Gallery.Core.Exceptions;

// Only the scalar values accepted by ContextualData.Add can appear in the dictionary.
[JsonSerializable(typeof(ImmutableDictionary<string, object>), TypeInfoPropertyName = "Values")]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTime))]
internal partial class DiagnosticJson : JsonSerializerContext;
