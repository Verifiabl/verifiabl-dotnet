using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Verifiabl.Testing;

internal sealed class TransportFaultCase
{
    private const string Ecosystem = "dotnet";

    private TransportFaultCase(JsonObject json, JsonObject defaults)
    {
        Name = json["name"]!.GetValue<string>();
        MaxRetries = Setting(json, defaults, "maxRetries").GetValue<int>();
        Timeout = TimeSpan.FromMilliseconds(Setting(json, defaults, "timeoutMs").GetValue<double>());
        Idempotent = Setting(json, defaults, "retry").GetValue<string>() == "transient";
        IdempotencyKey = Setting(json, defaults, "idempotencyKey").GetValue<string>();
        ParseBody = json["parseBody"]?.GetValue<bool>() ?? false;
        TokenAge = TimeSpan.FromSeconds(json["tokenAgeSeconds"]?.GetValue<double>() ?? 0);
        TokenSteps = Steps(json["token"]);
        ApiSteps = Steps(json["api"]);
        Construct = json["construct"]?.AsObject();
        Expect = json["expect"]!.AsObject();
        Difference = json["differences"]?[Ecosystem]?.GetValue<string>();
    }

    internal string Name { get; }

    internal int MaxRetries { get; }

    internal TimeSpan Timeout { get; }

    internal bool Idempotent { get; }

    internal string IdempotencyKey { get; }

    internal bool ParseBody { get; }

    internal TimeSpan TokenAge { get; }

    internal IReadOnlyList<JsonObject> TokenSteps { get; }

    internal IReadOnlyList<JsonObject> ApiSteps { get; }

    internal JsonObject? Construct { get; }

    internal JsonObject Expect { get; }

    internal string? Difference { get; }

    internal static TransportFaultCase FromJson(JsonObject json, JsonObject defaults) => new(json, defaults);

    private static JsonNode Setting(JsonObject json, JsonObject defaults, string name) =>
        json[name] ?? defaults[name]!;

    private static IReadOnlyList<JsonObject> Steps(JsonNode? steps) =>
        steps is null ? [] : steps.AsArray().Select(step => step!.AsObject()).ToList();
}

internal static class TransportFaultCases
{
    private static readonly Lazy<IReadOnlyDictionary<string, TransportFaultCase>> Cases = new(Load);

    internal static IEnumerable<string> Names => Cases.Value.Keys;

    internal static TransportFaultCase Find(string name) => Cases.Value[name];

    private static IReadOnlyDictionary<string, TransportFaultCase> Load()
    {
        char separator = System.IO.Path.DirectorySeparatorChar;
        string directory = AppContext.BaseDirectory.TrimEnd(separator, System.IO.Path.AltDirectorySeparatorChar);
        string path = directory + separator + "Fixtures" + separator + "transport-fault-cases-v1.json";
        JsonObject fixture = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        JsonObject defaults = fixture["defaults"]!.AsObject();
        return fixture["cases"]!
            .AsArray()
            .Select(json => TransportFaultCase.FromJson(json!.AsObject(), defaults))
            .ToDictionary(faultCase => faultCase.Name);
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class TransportFaultCaseNamesAttribute : DataAttribute
{
    public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
        TransportFaultCases.Names.Select(name => new object[] { name });
}

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Verifiabl.Testing.TransportFaultCaseDiscoverer", TestAssembly.Name)]
public sealed class TransportFaultCaseTheoryAttribute : TheoryAttribute
{
}

public sealed class TransportFaultCaseDiscoverer : TheoryDiscoverer
{
    public TransportFaultCaseDiscoverer(IMessageSink diagnosticMessageSink)
        : base(diagnosticMessageSink)
    {
    }

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo theoryAttribute,
        object[] dataRow)
    {
        string? difference = TransportFaultCases.Find((string)dataRow[0]).Difference;
        return difference is null
            ? base.CreateTestCasesForDataRow(discoveryOptions, testMethod, theoryAttribute, dataRow)
            : CreateTestCasesForSkippedDataRow(discoveryOptions, testMethod, theoryAttribute, dataRow, difference);
    }
}

/// <summary>
/// The test assembly's name, which xunit needs to find a discoverer. Each
/// test project compiles this file into an assembly of its own.
/// </summary>
internal static class TestAssembly
{
#if VERIFIER_TESTS
    internal const string Name = "Verifiabl.Verifier.Tests";
#else
    internal const string Name = "Verifiabl.Tests";
#endif
}
