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

using BinStash.Cli.Services.Releases;
using FluentAssertions;
using Grpc.Core;

namespace BinStash.Cli.Tests.Services;

public class LostChunkRecoveryTests
{
    private static RpcException LostChunks()
        => new(new Status(StatusCode.DataLoss, "2 chunk(s) were lost by the server's chunk store."),
            new Metadata { { LostChunkRecovery.TrailerKey, "aa,bb" } });

    [Fact]
    public async Task Lost_chunks_are_reuploaded_and_the_definitions_retried()
    {
        var attempts = 0;
        var reuploads = 0;
        var log = new List<string>();

        await LostChunkRecovery.UploadFileDefinitionsAsync(
            () => ++attempts == 1 ? throw LostChunks() : Task.CompletedTask,
            () => { reuploads++; return Task.FromResult(2); },
            log.Add);

        attempts.Should().Be(2);
        reuploads.Should().Be(1);
        log.Should().ContainSingle().Which.Should().Contain("lost");
    }

    [Fact]
    public async Task Nothing_left_to_reupload_ends_the_retries_with_the_servers_error()
    {
        var attempts = 0;

        var act = () => LostChunkRecovery.UploadFileDefinitionsAsync(
            () => { attempts++; throw LostChunks(); },
            () => Task.FromResult(0));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.DataLoss);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task Retries_are_bounded()
    {
        var attempts = 0;

        var act = () => LostChunkRecovery.UploadFileDefinitionsAsync(
            () => { attempts++; throw LostChunks(); },
            () => Task.FromResult(1));

        await act.Should().ThrowAsync<RpcException>();
        attempts.Should().Be(LostChunkRecovery.MaxAttempts);
    }

    [Theory]
    [InlineData(StatusCode.InvalidArgument, true)]   // a client error is not retried
    [InlineData(StatusCode.Internal, true)]          // a loss an upload cannot repair
    [InlineData(StatusCode.DataLoss, false)]         // no trailer: not the recoverable kind
    public async Task Other_failures_are_not_retried(StatusCode status, bool withTrailer)
    {
        var attempts = 0;
        var trailers = withTrailer && status != StatusCode.DataLoss ? new Metadata { { LostChunkRecovery.TrailerKey, "aa" } } : new Metadata();

        var act = () => LostChunkRecovery.UploadFileDefinitionsAsync(
            () => { attempts++; throw new RpcException(new Status(status, "no"), trailers); },
            () => Task.FromResult(1));

        await act.Should().ThrowAsync<RpcException>();
        attempts.Should().Be(1);
    }
}
