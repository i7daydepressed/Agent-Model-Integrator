"""Export a source directory and a reproducible ZIP from an explicit file list."""

import argparse
import hashlib
from pathlib import Path
import re
import stat
import zipfile


ROOT = Path(__file__).resolve().parents[1]
PACKAGE_NAME = "AgentModelIntegrator"
FILES = (
    ".dockerignore",
    ".editorconfig",
    ".env.example",
    ".gitattributes",
    ".github/workflows/checks.yml",
    ".gitignore",
    "AGENTS.md",
    "AMI_v0.1.5_to_v0.2.0_migration.md",
    "AMI_v0.2.0_TZ.md",
    "AMI_v0.2.0_package_plan.md",
    "AMI_v0.2.0_research.md",
    "AgentModelIntegrator.csproj",
    "Api/GatewayError.cs",
    "Api/RetryAfterPolicy.cs",
    "Api/GatewayServer.cs",
    "Api/GlobalExceptionHandler.cs",
    "Api/JsonResponseWriter.cs",
    "Api/LocalRouter.cs",
    "Api/RequestBody.cs",
    "Clients/ChatCompletionsProvider.cs",
    "Clients/RequestWindow.cs",
    "Clients/CloudModelProvider.cs",
    "Clients/CustomModelProvider.cs",
    "Clients/SberAiStudioProvider.cs",
    "Clients/CloudRuClient.cs",
    "Clients/ExaSearchClient.cs",
    "Clients/IModelProvider.cs",
    "Clients/ProviderCatalogReader.cs",
    "Codex/CodexModelCatalogAdapter.cs",
    "Codex/CodexModelLabel.cs",
    "Codex/CodexModelSelection.cs",
    "Codex/CodexTurnReader.cs",
    "Codex/LocalCommands.cs",
    "Codex/ModelCommands.cs",
    "Codex/ModelCatalog.cs",
    "Codex/ModelProbe.cs",
    "Codex/SearchCommands.cs",
    "Configuration/CloudCredential.cs",
    "Configuration/ConnectionSettingsStore.cs",
    "Configuration/GatewaySettings.cs",
    "Configuration/IProviderVault.cs",
    "Configuration/KeychainQuery.cs",
    "Configuration/LocalAddress.cs",
    "Configuration/KeyOwnerNative.cs",
    "Configuration/KeyTransport.cs",
    "Configuration/MacKeyOwner.cs",
    "Configuration/MacKeyAccess.cs",
    "Configuration/MacProviderVault.cs",
    "Configuration/ProviderId.cs",
    "Configuration/RequestLimits.cs",
    "Configuration/RouteSettings.cs",
    "Configuration/ServiceLease.cs",
    "Configuration/ServiceLocation.cs",
    "Controllers/HealthController.cs",
    "Controllers/ModelsController.cs",
    "Controllers/ResponsesController.cs",
    "Controllers/SearchController.cs",
    "Desktop/Ami.Desktop.csproj",
    "Desktop/AboutPanel.cs",
    "Desktop/CheckReporter.cs",
    "Desktop/DashboardPanel.cs",
    "Desktop/DashboardStyle.cs",
    "Desktop/DesktopApplication.cs",
    "Desktop/DesktopPaths.cs",
    "Desktop/DesktopShell.cs",
    "Desktop/KeyClient.cs",
    "Desktop/KeyOwner.swift",
    "Desktop/KeyWindow.cs",
    "Desktop/MenuCommand.cs",
    "Desktop/ProbePanel.cs",
    "Desktop/ModelDetailsPanel.cs",
    "Desktop/ModelSettingsPanel.cs",
    "Desktop/ProfilePanel.cs",
    "Desktop/ReleaseFeed.cs",
    "Desktop/Profiles/CodexClientInstallation.cs",
    "Desktop/Profiles/CodexFieldChange.cs",
    "Desktop/Profiles/CodexFileIdentity.cs",
    "Desktop/Profiles/CodexProfileAdapter.cs",
    "Desktop/Profiles/CodexProfileDirectory.cs",
    "Desktop/Profiles/CodexProfileEdit.cs",
    "Desktop/Profiles/CodexProfileFailure.cs",
    "Desktop/Profiles/CodexProfileFile.cs",
    "Desktop/Profiles/CodexProfileKind.cs",
    "Desktop/Profiles/CodexProfilePlan.cs",
    "Desktop/Profiles/CodexProfileResult.cs",
    "Desktop/Profiles/CodexProfileText.cs",
    "Desktop/Program.cs",
    "Desktop/ServiceClient.cs",
    "Desktop/ServiceSession.cs",
    "Desktop/ServiceState.cs",
    "Desktop/ServiceStatus.cs",
    "Desktop/StatusWindow.cs",
    "Dockerfile",
    "Dto/ActionGrant.cs",
    "Dto/CacheConvention.cs",
    "Dto/CatalogModel.cs",
    "Dto/CatalogStatus.cs",
    "Dto/ChatAdapterOptions.cs",
    "Dto/ChatProtocol.cs",
    "Dto/ClientUsage.cs",
    "Dto/CodexTurn.cs",
    "Dto/DashboardModel.cs",
    "Dto/DashboardApplication.cs",
    "Dto/DashboardSettings.cs",
    "Dto/DashboardProbe.cs",
    "Dto/DashboardProvider.cs",
    "Dto/DashboardView.cs",
    "Dto/DashboardSnapshot.cs",
    "Dto/ExpectedSearch.cs",
    "Dto/KeyAction.cs",
    "Dto/KeyOutcome.cs",
    "Dto/KeyProblem.cs",
    "Dto/KeyProviderConfig.cs",
    "Dto/KeyProviderEdit.cs",
    "Dto/KeyProviderEntry.cs",
    "Dto/KeyStage.cs",
    "Dto/KeyReceipt.cs",
    "Dto/KeySlot.cs",
    "Dto/LocalDefinition.cs",
    "Dto/ModelIdentity.cs",
    "Dto/ModelSelection.cs",
    "Dto/PreparedChatRequest.cs",
    "Dto/ModelSettings.cs",
    "Dto/ModelOverride.cs",
    "Dto/ProviderBinding.cs",
    "Dto/ProviderCatalog.cs",
    "Dto/ProviderModel.cs",
    "Dto/ProviderUsage.cs",
    "Dto/SearchContext.cs",
    "Dto/SearchPermission.cs",
    "Dto/SearchResult.cs",
    "Dto/SearchSource.cs",
    "Dto/SelectedRoute.cs",
    "Dto/SelectionError.cs",
    "Dto/SelectionResult.cs",
    "Dto/ToolName.cs",
    "Exceptions/KeyStorageException.cs",
    "Exceptions/JsonSizeException.cs",
    "Exceptions/CatalogBusyException.cs",
    "Exceptions/ProviderReplyException.cs",
    "Exceptions/ReplyWriteException.cs",
    "Exceptions/RequestValidationException.cs",
    "HOW_IT_WORKS.md",
    "Makefile",
    "Mappers/ChatRequestMapper.cs",
    "Mappers/ProviderErrorMapper.cs",
    "Mappers/ChatResponseMapper.cs",
    "Mappers/ExternalMessageMapper.cs",
    "Mappers/LimitedToolBuffer.cs",
    "Mappers/McpSearchMapper.cs",
    "Mappers/NativeSearchMapper.cs",
    "Mappers/SearchSourceMapper.cs",
    "Program.cs",
    "README.md",
    "Serialization/ChatJson.cs",
    "Serialization/JsonInput.cs",
    "Services/ConnectionRegistry.cs",
    "Services/DashboardService.cs",
    "Services/KeyService.cs",
    "Services/ManagedConnection.cs",
    "Services/ManagedService.cs",
    "Services/ModelActivity.cs",
    "Services/ModelCatalogService.cs",
    "Services/ProviderSnapshot.cs",
    "Services/ResponseService.cs",
    "Services/SearchBindings.cs",
    "Services/SearchPermissionStore.cs",
    "Services/ServiceChannel.cs",
    "Services/TokenAccountingService.cs",
    "Services/WebSearchService.cs",
    "Streaming/ChatStream.cs",
    "Streaming/ClientReply.cs",
    "Streaming/FunctionParts.cs",
    "Streaming/ServerEvents.cs",
    "appsettings.json",
    "compose.yaml",
    "docs/AMI-monochrome-v3.svg",
    "docs/AMI-menu-bar.svg",
    "docs/AMI_gateway_comparison.md",
    "docs/v0.0.1/initial_to_v0.0.1_migration.md",
    "docs/v0.1.0/AMI_v0.0.1_to_v0.1.0_migration.md",
    "docs/v0.1.0/AMI_v0.1.0_TZ.md",
    "docs/v0.1.0/AMI_v0.1.0_package_plan.md",
    "docs/v0.1.5/AMI_v0.1.0_to_v0.1.5_migration.md",
    "docs/v0.1.5/AMI_v0.1.5_TZ.md",
    "docs/v0.1.5/AMI_v0.1.5_package_plan.md",
    "docs/v0.1.5/AMI_v0.1.5_research.md",
    "tests/Ami.Tests.csproj",
    "tests/CatalogFixture.cs",
    "tests/QuotaClock.cs",
    "tests/ConnectionFixture.cs",
    "tests/ConnectionTests.cs",
    "tests/FailingWriteStream.cs",
    "tests/FixtureProvider.cs",
    "tests/MemoryVault.cs",
    "tests/KeyServiceTests.cs",
    "tests/ModelCatalogTests.cs",
    "tests/SberTests.cs",
    "tests/Profiles/Ami.ProfileTests.csproj",
    "tests/Profiles/CodexProfileTests.cs",
    "tests/Profiles/ProfilePanelTests.cs",
    "tests/Profiles/ReleaseFeedTests.cs",
    "tests/Profiles/DashboardTests.cs",
    "tests/Profiles/Program.cs",
    "tests/ProviderVaultTests.cs",
    "tests/SearchClock.cs",
    "tests/SingleByteStream.cs",
    "tests/StartedResponseFeature.cs",
    "tests/ToolStreamTests.cs",
    "tests/UnitTests.cs",
    "tests/ami_regression_cases.py",
    "tests/check_catalog.py",
    "tests/check_sber.py",
    "tests/check_dashboard.py",
    "tests/check_window.py",
    "tests/check_limits.py",
    "tests/check_quota.py",
    "tests/check_connections.py",
    "tests/check_container.py",
    "tests/check_desktop.py",
    "tests/check_mac_upgrade.py",
    "tests/DesktopEvent.swift",
    "tests/check_load.py",
    "tests/check_responses.py",
    "tests/check_search.py",
    "tests/check_service.py",
    "tests/compose.test.yaml",
    "tests/fixture_cloud.py",
    "tests/fixture_search.py",
    "tests/local_forwarder.py",
    "tests/probe_catalog_codex.py",
    "tests/probe_selection_codex.py",
    "tests/probe_limits_codex.py",
    "tests/probe_codex.py",
    "tests/probe_compose.py",
    "tests/probe_ami_upgrade.py",
    "tests/probe_upgrade.py",
    "tests/test_connect.py",
    "tests/test_distribution.py",
    "tests/test_probe_codex.py",
    "tests/test_secrets.py",
    "tests/test_upgrade.py",
    "tools/build_desktop.py",
    "tools/check_secrets.py",
    "tools/connect_codex.py",
    "tools/package.py",
    "tools/upgrade.py",
)

# Extra guard for accidental copied values. Review the exported diff before publishing.
PRIVATE = re.compile(
    r"(?i)(?:/(?:Users|home)/[^/\s]+/|(?:drive|docs)\.google\.com/|"
    r"[\w.+-]+@[\w.-]+\.[a-z]{2,}|\bami-[a-f0-9]{48}|/giga-[a-f0-9]{32,}|/ami-[a-f0-9]{32,}/|"
    r"(?m:(?:^|(?<!\$)[{,])[ \t]*(?:export[ \t]+)?[\"']?CLOUD_RU_API_KEY[\"']?[ \t]*[=:][ \t]*[\"']?[a-z0-9_.~+/=-]+)|"
    r"-----BEGIN [A-Z ]*PRIVATE KEY-----|\b(?:sk-|ghp_|github_pat_)[a-z0-9_-]{24,}|"
    r"\beyJ[a-z0-9_-]{12,}\.[a-z0-9_-]{16,}\.[a-z0-9_-]{8,})"
)


def sources(root):
    result = {}
    for name in sorted(FILES):
        path = root / name
        if path.resolve() != path or not path.is_file():
            raise ValueError(f"Missing or symlinked source: {name}")
        data = path.read_bytes()
        text = data.decode("utf-8")
        if PRIVATE.search(text) or "\0" in text:
            raise ValueError(f"Check for private or non-text data in {name}")
        if name == ".env.example":
            values = [
                line.strip()
                for line in text.splitlines()
                if line.strip() and not line.lstrip().startswith("#")
            ]
            if values != ["CLOUD_RU_API_KEY=", "AMI_COMPACTION_MODE=manual", "AMI_AUTO_COMPACT_TOKEN_LIMIT=258000"]:
                raise ValueError("Expected a blank example key and the default compaction threshold")
        result[name] = data
    return result


def export(destination):
    files = sources(ROOT)
    tree = destination / PACKAGE_NAME
    archive = destination / f"{PACKAGE_NAME}.zip"
    checksum = destination / f"{PACKAGE_NAME}.zip.sha256"
    if any(p.exists() or p.is_symlink() for p in (tree, archive, checksum)):
        raise FileExistsError("Choose a new output directory or move the previous export")
    tree.mkdir(parents=True)
    with zipfile.ZipFile(archive, "x") as out:
        for name, data in files.items():
            path = tree / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
            info = zipfile.ZipInfo(f"{PACKAGE_NAME}/{name}", date_time=(1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | 0o644) << 16
            out.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(archive) as check:
        if (
            len(check.infolist()) != len(files)
            or check.testzip()
            or any(check.read(f"{PACKAGE_NAME}/{name}") != (tree / name).read_bytes() for name in files)
        ):
            raise RuntimeError("Directory and ZIP differ")
    digest = f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}"
    with checksum.open("x", encoding="ascii", newline="\n") as out:
        out.write(digest + "\n")
    print(f"{len(files)} files in {tree}")
    print(digest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / "dist")
    export(parser.parse_args().output)
