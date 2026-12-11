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

using BinStash.Core.Chunking;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;

namespace BinStash.Cli.Commands.Analyze;

[Command("analyze chunker", Description = "Recommends chunker settings based on the target folder's content.")]
public partial class AnalyzeChunkerCommand : ICommand
{
    [CommandOption("target", 't', Description = "The target folder to analyze for chunker settings.")]
    public required string TargetFolder { get; set; } = string.Empty;
    
    public async ValueTask ExecuteAsync(IConsole console)
    {
        if (!Directory.Exists(TargetFolder))
            throw new CommandException($"The specified target folder '{TargetFolder}' does not exist.");

        RecommendationResult recommendation;
        try
        {
            recommendation = await FastCdcChunker.RecommendSettingsAsync(TargetFolder, ChunkAnalysisTarget.Dedupe, console.WriteLine, console.RegisterCancellationHandler());
        }
        catch (InvalidOperationException ex)
        {
            // No files, or only empty ones: a usage problem, not a crash.
            throw new CommandException(ex.Message, innerException: ex);
        }

        await console.Output.WriteLineAsync("Recommended Chunker Settings:");
        await console.Output.WriteLineAsync(recommendation.Summary);
    }
}