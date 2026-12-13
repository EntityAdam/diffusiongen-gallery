using System.Text;
using System.Text.Json.Nodes;

namespace Gallery.Stress.Core;

public sealed record SyntheticMetadata(string Prompt, string Workflow, string StoredMetadata);

public static class ComfyMetadataFaker
{
    public static SyntheticMetadata Create(int seed, long index, int metadataBytes, int width, int height)
    {
        var random = new Random(Seed(seed, index));
        string[] subjects = ["misty mountains", "a copper observatory", "a forest river", "an illuminated city", "a distant nebula"];
        static JsonObject Node(string type, JsonObject inputs) => new() { ["class_type"] = type, ["inputs"] = inputs };
        var prompt = new JsonObject
        {
            ["1"] = Node("CheckpointLoaderSimple", new JsonObject
            {
                ["ckpt_name"] = $"synthetic-model-{random.Next(1, 5)}.safetensors"
            }),
            ["2"] = Node("CLIPTextEncode", new JsonObject
            {
                ["text"] = $"{subjects[random.Next(subjects.Length)]}, intricate detail, cinematic light, variation {seed}-{index}",
                ["clip"] = new JsonArray("1", 1)
            }),
            ["3"] = Node("CLIPTextEncode", new JsonObject
            {
                ["text"] = "blur, noise, low quality", ["clip"] = new JsonArray("1", 1)
            }),
            ["4"] = Node("EmptyLatentImage", new JsonObject
            {
                ["width"] = width, ["height"] = height, ["batch_size"] = 1
            }),
            ["5"] = Node("KSampler", new JsonObject
            {
                ["seed"] = random.NextInt64(),
                ["steps"] = random.Next(20, 41),
                ["cfg"] = random.Next(5, 10),
                ["sampler_name"] = "euler",
                ["scheduler"] = "normal",
                ["denoise"] = 1.0,
                ["model"] = new JsonArray("1", 0),
                ["positive"] = new JsonArray("2", 0),
                ["negative"] = new JsonArray("3", 0),
                ["latent_image"] = new JsonArray("4", 0)
            }),
            ["6"] = Node("VAEDecode", new JsonObject
            {
                ["samples"] = new JsonArray("5", 0), ["vae"] = new JsonArray("1", 2)
            }),
            ["7"] = Node("SaveImage", new JsonObject
            {
                ["images"] = new JsonArray("6", 0), ["filename_prefix"] = "synthetic"
            })
        }.ToJsonString();
        var nodes = new JsonArray();
        var paddingBytes = Math.Max(0, metadataBytes - Encoding.UTF8.GetByteCount(prompt) - 150);
        for (var n = 0; paddingBytes > 0; n++)
        {
            var length = Math.Min(1024, paddingBytes);
            var text = new string(Enumerable.Range(0, length).Select(_ => (char)('a' + random.Next(26))).ToArray());
            nodes.Add(new JsonObject
            {
                ["id"] = n + 1, ["type"] = "Note", ["pos"] = new JsonArray(random.Next(2000), random.Next(2000)),
                ["widgets_values"] = new JsonArray(text)
            });
            paddingBytes -= Math.Min(paddingBytes, length + 90);
        }
        var workflow = new JsonObject { ["version"] = 0.4, ["nodes"] = nodes, ["links"] = new JsonArray() }.ToJsonString();
        var stored = new JsonObject
        {
            ["png"] = new JsonArray(
                new JsonObject { ["Keyword"] = "prompt", ["Value"] = prompt },
                new JsonObject { ["Keyword"] = "workflow", ["Value"] = workflow })
        }.ToJsonString();
        return new(prompt, workflow, stored);
    }

    // Do not use HashCode.Combine: its salt changes between processes.
    public static int Seed(int seed, long index)
    {
        var value = unchecked((ulong)index + (uint)seed * 0x9e3779b97f4a7c15UL);
        value = (value ^ (value >> 30)) * 0xbf58476d1ce4e5b9UL;
        value = (value ^ (value >> 27)) * 0x94d049bb133111ebUL;
        return unchecked((int)(value ^ (value >> 31)));
    }
}
