using System.Text.Json.Nodes;
using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class ReceivedTextureRingTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("[1,2,3,4]")]
    [InlineData("[1,2,-2]")]
    [InlineData("[1,2,0]")]
    [InlineData("[1,2,1]")]
    public void RejectsInvalidRingBeforeTakingOwnership(string json) =>
        Assert.Throws<InvalidDataException>(() => ReceivedTextureRing.Parse(JsonNode.Parse(json)));
}
