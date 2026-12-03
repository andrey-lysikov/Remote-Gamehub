//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Text;
using RemoteGameHub.Protocol;
using Xunit;

namespace RemoteGameHub.Tests;

// The one shape of request the server reads: a line, a query string, sometimes a body.
public class HttpRequestTests
{
    private static Task<HttpRequest?> Read(string text, byte[]? body = null)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        if (body is not null) bytes = bytes.Concat(body).ToArray();

        return HttpRequest.ReadAsync(new MemoryStream(bytes), CancellationToken.None);
    }

    [Fact]
    public async Task Path_and_query_are_split_and_decoded()
    {
        var request = await Read("GET /pair?uniqueid=0123&devicename=Living%20room&flag HTTP/1.1\r\nHost: x\r\n\r\n");

        Assert.NotNull(request);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/pair", request.Path);
        Assert.Equal("0123", request.Query("uniqueid"));
        Assert.Equal("Living room", request.Query("DeviceName"));
        Assert.Equal(string.Empty, request.Query("flag"));
        Assert.Null(request.Query("absent"));
        Assert.Empty(request.Body);
    }

    [Fact]
    public async Task A_body_is_read_to_its_declared_length()
    {
        var picture = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var request = await Read($"POST /?upload=3 HTTP/1.1\r\nContent-Length: {picture.Length}\r\n\r\n", picture);

        Assert.NotNull(request);
        Assert.Equal("3", request.Query("upload"));
        Assert.Equal(picture, request.Body);
    }

    [Fact]
    public async Task Session_keys_are_never_written_to_the_log_even_in_part()
    {
        var request = await Read("GET /launch?RIKEY=0123456789ABCDEFFEDCBA9876543210&mode=1920x1080x60 HTTP/1.1\r\n\r\n");

        Assert.NotNull(request);
        Assert.Contains("RIKEY=<redacted>", request.QueryForLog);
        Assert.Contains("mode=1920x1080x60", request.QueryForLog);
        Assert.DoesNotContain("0123456789ABCDEF", request.QueryForLog);
        Assert.Equal("0123456789ABCDEFFEDCBA9876543210", request.Query("rikey"));
    }

    [Fact]
    public async Task The_launch_client_id_is_metadata_and_does_not_replace_certificate_identity()
    {
        var request = await Read("GET /launch?appid=1&rikey=0123456789ABCDEFFEDCBA9876543210&rikeyid=7&uniqueid=ABCDEF0123456789&uuid=random HTTP/1.1\r\n\r\n");
        var launch = GameStreamServer.ReadLaunchRequest(request!);

        Assert.NotNull(launch);
        Assert.Equal("abcdef0123456789", launch.ClientId);
        Assert.Equal("0123456789ABCDEFFEDCBA9876543210", Convert.ToHexString(launch.RiKey));

        var known = new KnownClient(1, "0123456789ABCDEF", "Living-room TV", "certificate fingerprint",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var identified = GameStreamServer.IdentifyClient(launch, known);
        Assert.Equal("Living-room TV", identified.ClientName);
        Assert.Equal("0123456789ABCDEF", identified.PairedClientId);
        Assert.Equal(launch.RiKey, identified.RiKey);
        Assert.Equal(launch.RiKeyId, identified.RiKeyId);
    }

    [Fact]
    public async Task A_different_reported_client_id_never_overwrites_the_paired_identity()
    {
        var request = await Read("GET /launch?appid=1&rikey=0123456789ABCDEFFEDCBA9876543210&rikeyid=7&uniqueid=ABCDEF0123456789 HTTP/1.1\r\n\r\n");
        var launch = GameStreamServer.ReadLaunchRequest(request!)!;
        var known = new KnownClient(1, "original-id", "Living-room TV", "fingerprint",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var identified = GameStreamServer.IdentifyClient(launch, known);

        Assert.Equal("original-id", identified.PairedClientId);
        Assert.Equal("abcdef0123456789", identified.ClientId);
    }

    [Theory]
    [InlineData("riKey")]
    [InlineData("RIKEY")]
    [InlineData("api-key")]
    [InlineData("api_key")]
    [InlineData("access-token")]
    [InlineData("client-secret")]
    [InlineData("password")]
    public void Secret_query_names_are_case_and_separator_insensitive(string name)
    {
        Assert.True(HttpRequest.IsSecret(name));
    }

    [Fact]
    public async Task Encoded_secret_names_do_not_leak_and_client_id_is_not_shortened_as_a_secret()
    {
        var request = await Read("GET /launch?ri%6bey=very-secret-key&uniqueid=ABCDEF0123456789abcdef0123456789abcdef HTTP/1.1\r\n\r\n");

        Assert.NotNull(request);
        Assert.Contains("rikey=<redacted>", request.QueryForLog);
        const string id = "ABCDEF0123456789abcdef0123456789abcdef";
        var expected = "uniqueid=" + id[..24] + "…";
        Assert.Contains(expected, request.QueryForLog);
        Assert.DoesNotContain("very-secret-key", request.QueryForLog);
    }

    [Fact]
    public void A_valid_64_character_launch_client_id_is_preserved()
    {
        var id = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
        Assert.Equal(id.ToLowerInvariant(), GameStreamServer.ReadClientId(id));
    }

    [Theory]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0")]
    public async Task An_invalid_or_oversized_launch_client_id_is_ignored(string id)
    {
        var request = await Read("GET /launch?appid=1&rikey=0123456789ABCDEFFEDCBA9876543210&rikeyid=7&uniqueid=" + id + " HTTP/1.1\r\n\r\n");

        Assert.Null(GameStreamServer.ReadLaunchRequest(request!)!.ClientId);
    }

    [Fact]
    public async Task A_connection_that_ends_early_is_null_not_an_error()
    {
        Assert.Null(await Read("GET /serverinfo HTTP/1.1\r\nHost: x\r\n"));
        Assert.Null(await Read("POST / HTTP/1.1\r\nContent-Length: 10\r\n\r\n", new byte[3]));
        Assert.Null(await Read(string.Empty));
    }

    [Fact]
    public async Task The_query_is_shortened_for_the_log()
    {
        var request = await Read("GET /pair?clientcert=" + new string('a', 100) + " HTTP/1.1\r\n\r\n");

        Assert.NotNull(request);
        Assert.Contains("clientcert=" + new string('a', 24) + "…", request.QueryForLog);
        Assert.DoesNotContain(new string('a', 25), request.QueryForLog);
    }

    [Fact]
    public void The_answer_declares_utf8_and_carries_the_status()
    {
        var xml = GameStreamServer.BuildDocument(x => x.WriteElementString("paired", "1"), 503);

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);
        Assert.Contains("<root status_code=\"503\">", xml);
        Assert.Contains("<paired>1</paired>", xml);
    }
}
