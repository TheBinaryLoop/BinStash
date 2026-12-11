// Copyright (C) 2025-2026  Lukas Eßmann
// 
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
// 
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
// 
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using BinStash.Cli.Commands;
using BinStash.Cli.Commands.Analyze;
using BinStash.Cli.Commands.Release;
using BinStash.Cli.Services.Analysis;
using BinStash.Cli.Services.Releases;
using BinStash.Core.Ingestion.Abstractions;
using BinStash.Core.Ingestion.Execution;
using BinStash.Core.Ingestion.Formats.Plain;
using BinStash.Core.Ingestion.Formats.Zip;
using CliFx;
using Microsoft.Extensions.DependencyInjection;

namespace BinStash.Cli;

public static class Program
{
    public static async Task<int> Main()
    {
        var app = BuildApplication();

        try
        {
            return await app.RunAsync();
        }
        catch (FormatException ex) when (IsCliFxStackTraceParseFailure(ex))
        {
            // CliFx renders unhandled exceptions as "ERROR", then the exception type and message,
            // and only then parses the stack trace. Its parser does not understand the NativeAOT
            // frame format ("at Type.Method(Args) + 0x1f"), so it throws after the message has
            // already been written to stderr. Treat it as the failure it reports instead of
            // letting it escape and crash the process.
            return 1;
        }
    }

    private static bool IsCliFxStackTraceParseFailure(FormatException ex) =>
        ex.Message.StartsWith("Failed to parse stacktrace", StringComparison.Ordinal);

    /// <param name="console">The console to use instead of the process's; for tests.</param>
    internal static CommandLineApplication BuildApplication(CliFx.Infrastructure.IConsole? console = null) =>
        new CommandLineApplicationBuilder()
            .AddCommandsFromThisAssembly()
            .UseConsole(console ?? new CliFx.Infrastructure.SystemConsole())
            .UseTypeInstantiator(_ =>
            {
                var services = new ServiceCollection();
                
                // Register services
                
                // Core ingestion/execution services
                services.AddSingleton<IInputDiscoveryService, InputDiscoveryService>();
                services.AddSingleton<IContentProcessor, ContentProcessor>();

                services.AddSingleton<IInputFormatDetector, DefaultInputFormatDetector>();
                services.AddSingleton<IIngestionPlanner, DefaultIngestionPlanner>();

                services.AddSingleton<ZipArchiveInspector>();
                services.AddSingleton<ZipEntryStreamFactory>();
                // Every ZIP is stored byte for byte. Semantic extraction stays off: it is lossy and
                // nothing can reconstruct or download its output.
                services.AddSingleton(new ZipIngestionOptions { EnableSemanticExtraction = false });
                services.AddSingleton<ZipMemberSelectionPolicy>();
                services.AddSingleton<ZipReconstructionPlanner>();
                services.AddSingleton<ZipRecipeBuilder>();
                
                services.AddSingleton<IInputFormatHandler, PlainFileFormatHandler>();
                services.AddSingleton<IInputFormatHandler, ZipFormatHandler>();
                services.AddSingleton<ReleasePackageBuilder>();
                services.AddSingleton<IReleaseIngestionEngine,  ReleaseIngestionEngine>();
                
                // CLI release services
                services.AddSingleton<ComponentMapLoader>();
                services.AddSingleton<ServerUploadPlanner>();
                services.AddSingleton<ReleaseAddOrchestrator>();

                // CLI analysis services
                services.AddSingleton<DedupAnalysisService>();
                
                // Register commands explicitly (generic overloads are AOT-safe; avoids IL2072 from AddTransient(Type))
                services.AddTransient<AuthRootCommand>();
                services.AddTransient<AuthLoginCommand>();
                services.AddTransient<AuthLogoutCommand>();
                services.AddTransient<AuthLogoutAllCommand>();
                services.AddTransient<AuthListCommand>();
                services.AddTransient<ChunkStoreRootCommand>();
                services.AddTransient<ChunkStoreListCommand>();
                services.AddTransient<ChunkStoreAddCommand>();
                services.AddTransient<ChunkStoreDeleteCommand>();
                services.AddTransient<ChunkStoreShowCommand>();
                services.AddTransient<ReleasesRootCommand>();
                services.AddTransient<ReleasesListCommand>();
                services.AddTransient<ReleaseAddCommand>();
                services.AddTransient<ReleaseDeleteCommand>();
                services.AddTransient<ReleaseDownloadCommand>();
                services.AddTransient<ReleaseInstallCommand>();
                services.AddTransient<RepoRootCommand>();
                services.AddTransient<RepoListCommand>();
                services.AddTransient<RepoAddCommand>();
                services.AddTransient<AnalyzeCommand>();
                services.AddTransient<AnalyzeChunkerCommand>();
                services.AddTransient<TestBaseCommand>();
                services.AddTransient<TestSerializationCommand>();
                services.AddTransient<SvnImportTagsCommand>();

                return services.BuildServiceProvider();
            })
#if DEBUG
            .AllowDebugMode()
#endif
            .Build();
}