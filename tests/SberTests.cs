using System.Text.Json.Nodes;
using Ami.Clients;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Mappers;
using Ami.Services;

namespace Ami.Tests;

internal static class SberTests {
    private static int passed;

    public static void Run() {
        CheckCatalog();
        CheckBodyLimit();
        if (!OperatingSystem.IsWindows()) {
            DirectoryInfo folder = Directory.CreateTempSubdirectory("ami-studio-");
            try {
                CheckRestart(folder.FullName);
            } finally {
                folder.Delete(recursive: true);
            }
        }
        Console.WriteLine($"PASS: Sber AI Studio, проверок {passed}");
    }

    private static void CheckCatalog() {
        var raw = new ProviderModel(SberAiStudioProvider.Large, "name", ["none"], null,
            CacheConvention.IncludedInInputAndTotal, false, "capabilities_unknown", true);
        ProviderModel large = SberAiStudioProvider.Describe(raw);
        ProviderModel small = SberAiStudioProvider.Describe(raw with { Id = SberAiStudioProvider.Small });
        Require(large.CacheConvention == CacheConvention.SeparateFromInputAndTotal && large.SupportsTools);
        Require(small.CacheConvention == CacheConvention.Unconfirmed && small.SupportsTools);
        Require(large.ContextWindow == 1_000_000 && small.ContextWindow == 1_000_000);
        Require(large.CompactAt == 258_000 && small.CompactAt == 258_000);
        ProviderModel omni = SberAiStudioProvider.Describe(raw with { Id = SberAiStudioProvider.Omni });
        Require(omni.TextOnly && !omni.SupportsTools && omni.ContextWindow == 131_072 && omni.CompactAt is null);
        Require(SberAiStudioProvider.Describe(raw with {
            Id = SberAiStudioProvider.Omni, UnavailableReason = "access_denied"
        }).UnavailableReason == "access_denied");
        Require(SberAiStudioProvider.Describe(raw with { Id = "extra" }).UnavailableReason == "capabilities_unknown");
        Require(SberAiStudioProvider.Describe(raw with { UnavailableReason = "access_denied" }).UnavailableReason == "access_denied");
        Require(SberAiStudioProvider.Describe(raw with { CapabilitiesOmitted = false }).UnavailableReason == "capabilities_unknown");
        ProviderModel explicitModel = SberAiStudioProvider.Describe(raw with {
            ContextWindow = 8192,
            Efforts = ["low"],
            CapabilitiesOmitted = false,
            UnavailableReason = null
        });
        Require(!explicitModel.SupportsTools && explicitModel.ContextWindow == 8192 && explicitModel.Efforts is ["low"]);
    }

    private static void CheckBodyLimit() {
        using IModelProvider provider = new SberAiStudioProvider();
        var options = new ChatAdapterOptions("test", SberAiStudioProvider.Large,
            CacheConvention.SeparateFromInputAndTotal, Protocol: provider.Protocol);
        var request = new JsonObject { ["model"] = "test", ["input"] = "a" };
        int overhead = ChatRequestMapper.Prepare(request, options, default).Payload.Length - 1;
        request["input"] = new string('a', 10_000_000 - overhead);
        Require(ChatRequestMapper.Prepare(request, options, default).Payload.Length == 10_000_000);
        request["input"] = new string('a', 10_000_001 - overhead);
        try {
            ChatRequestMapper.Prepare(request, options, default);
            throw new InvalidOperationException("accepted oversized Sber payload");
        } catch (RequestValidationException error) {
            Require(error.Code == "request_too_large");
        }
        Require(ChatRequestMapper.Prepare(request, options with { Protocol = null }, default).Payload.Length == 10_000_001);
    }

    private static void CheckRestart(string directory) {
        var vault = new MemoryVault();
        GatewaySettings settings = GatewaySettings.Load();
        var cloud = new ModelIdentity("cloudru", settings.Routes[0].ProviderModel);
        var first = new ModelIdentity("sber", SberAiStudioProvider.Large);
        var second = new ModelIdentity("sber", SberAiStudioProvider.Small);
        using (var initial = new ManagedConnection(directory, vault, settings)) {
            Require(initial.Catalog.ListProviders().Select(p => p.ProviderId).Order().SequenceEqual(["cloudru", "sber"]));
            initial.Registry.ReplaceKey("cloudru", "fixture-cloudru");
            initial.Registry.ReplaceKey("sber", "fixture-studio");
            ConfirmCatalog(initial.Registry);
            initial.Registry.SetSearch(cloud, true);
            initial.Registry.SetSearch(first, true);
            initial.Registry.SetSearch(second, true);
        }

        using var restarted = new ManagedConnection(directory, vault, settings);
        ConnectionRegistry registry = restarted.Registry;
        Require(registry.SearchGrant(first) is null);
        ConfirmCatalog(registry);
        Guid cloudRevision = registry.Revision("cloudru")!.Value;
        Guid original = registry.Revision("sber")!.Value;
        Require(registry.ReadKey("sber", original) == "fixture-studio");
        Require(registry.ReadKey("cloudru", original) is null);
        Require(registry.SearchGrant(first) is not null && registry.SearchGrant(second) is not null);
        Guid cloudGrant = registry.SearchGrant(cloud)!.Value;
        Require(registry.RecordProbe(cloud, cloudRevision, true));
        Require(registry.RecordProbe(first, original, true) && registry.RecordProbe(second, original, true));

        // пока запрос выполнялся, каталог изменился, но ключ остался прежним
        registry.Reconcile("sber", new HashSet<string> { second.ModelId }, "exa");
        Require(!registry.RecordProbe(first, original, false, keyRejected: true));
        Require(!registry.AccessVerified(second) && registry.AccessVerified(cloud));

        ConfirmCatalog(registry);
        registry.SetSearch(first, true);
        registry.ReplaceKey("sber", "fixture-replacement");
        ConfirmCatalog(registry);
        Guid current = registry.Revision("sber")!.Value;
        Require(registry.ReadKey("sber", original) is null && registry.ReadKey("sber", current) == "fixture-replacement");
        Require(registry.SearchGrant(first) is null && registry.SearchGrant(second) is null);
        Require(registry.RecordProbe(second, current, true));
        Require(!registry.RecordProbe(first, original, false, keyRejected: true) && registry.AccessVerified(second));
        registry.SetSearch(first, true);
        registry.RemoveKey("sber");
        Require(!registry.Configured("sber") && vault.Read("sber") is null && !registry.AccessVerified(second));
        registry.ReplaceKey("sber", "fixture-studio");
        ConfirmCatalog(registry);
        Require(registry.SearchGrant(first) is null);
        Require(registry.SearchGrant(cloud) == cloudGrant && registry.ReadKey("cloudru", cloudRevision) == "fixture-cloudru");
        Require(!File.ReadAllText(Path.Combine(directory, "connections.json")).Contains("fixture-"));

        void ConfirmCatalog(ConnectionRegistry target) {
            target.Reconcile("cloudru", new HashSet<string> { cloud.ModelId }, "exa");
            target.Reconcile("sber", new HashSet<string> { first.ModelId, second.ModelId }, "exa");
        }
    }

    private static void Require(bool condition) {
        if (!condition) {
            throw new InvalidDataException($"Sber check {passed + 1}");
        }
        passed++;
    }
}
