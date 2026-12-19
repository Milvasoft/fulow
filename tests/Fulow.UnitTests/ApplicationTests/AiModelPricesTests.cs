using FluentAssertions;
using Fulow.Application.Features.Ai.Connections;
using Fulow.Domain;
using Fulow.Domain.Enums;

namespace Fulow.UnitTests.ApplicationTests;

[Trait("AI", "Prices of single models of a connection.")]
public class AiModelPricesTests
{
    private static AiConnection Connection(params AiModelPrice[] prices) => new()
    {
        Name = "c", Provider = AiConnectionProvider.Anthropic, DefaultModel = "small", InputPricePerMillion = 1m, OutputPricePerMillion = 5m, ModelPrices = AiModelPrices.Format(prices)
    };

    private static AiModelPrice Price(string model, decimal input = 20m, decimal output = 100m) => new() { Model = model, InputPricePerMillion = input, OutputPricePerMillion = output };

    [Fact]
    public void AModelWithoutItsOwnPrices_ShouldHaveTheConnections()
    {
        Connection().PricesFor("large").Should().Be(new AiCallPrices(1m, 5m, 0.1m, 1.25m));
        Connection(Price("large")).PricesFor("other").Input.Should().Be(1m);
        Connection(Price("large")).PricesFor().Input.Should().Be(1m);
    }

    [Theory]
    [InlineData("large", 20)]
    [InlineData(" LARGE ", 20)]
    [InlineData("large-20260901", 20)]
    [InlineData("large-2026-09-01", 20)]
    [InlineData("large@20260901", 20)]
    [InlineData("large-mini", 1)]
    [InlineData("large-5", 1)]
    [InlineData("larg", 1)]
    public void AModelWithItsOwnPrices_ShouldBeFoundByItsNameAndItsDatedName(string model, int input)
        => Connection(Price("large")).PricesFor(model).Input.Should().Be(input);

    [Fact]
    public void TheModelAskedFor_ShouldWinOverTheReportedOne()
    {
        var connection = Connection(Price("alias", 2m), Price("real", 3m));

        connection.PricesFor("alias", "real").Input.Should().Be(2m);
        connection.PricesFor("latest", "real").Input.Should().Be(3m);
        connection.PricesFor(null, "real").Input.Should().Be(3m);
    }

    [Fact]
    public void CachePrices_ShouldFollowTheModelsOwnInputPrice()
    {
        Connection(Price("large")).PricesFor("large").CacheRead.Should().Be(2m);
        Connection(Price("large") with { CachedInputPricePerMillion = 1m, CacheWritePricePerMillion = 0m }).PricesFor("large").Should().Be(new AiCallPrices(20m, 100m, 1m, 0m));
    }

    [Fact]
    public void HasPrices_ShouldLookAtTheModel()
    {
        var connection = Connection(Price("large"), Price("small"));
        connection.InputPricePerMillion = null;

        connection.HasPrices("large").Should().BeTrue();
        connection.HasPrices("other").Should().BeFalse();
        connection.HasPrices().Should().BeTrue("the default model has its own prices");
    }

    [Fact]
    public void Format_WithoutPrices_ShouldStoreNothing()
    {
        AiModelPrices.Format([]).Should().BeNull();
        AiModelPrices.Format(null).Should().BeNull();
        AiModelPrices.Parse(null).Should().BeEmpty();
    }

    [Fact]
    public void Validation_ShouldRefuseHalfDoubleNegativeAndNamelessPrices()
    {
        Errors([Price("a"), Price("b")]).Should().BeEmpty();
        Errors(null).Should().BeEmpty();
        Errors([new AiModelPrice { Model = "a", InputPricePerMillion = 1m }]).Should().ContainSingle().Which.Should().Contain("'a'");
        Errors([Price("a"), Price("A ")]).Should().ContainSingle();
        Errors([Price("a", -1m)]).Should().ContainSingle();
        Errors([Price(" ")]).Should().ContainSingle();
        Errors([null]).Should().ContainSingle();
    }

    private static List<string> Errors(List<AiModelPrice> prices)
        => [.. new CreateAiConnectionCommandValidator().Validate(new CreateAiConnectionCommand { Name = "c", Provider = AiConnectionProvider.Anthropic, DefaultModel = "m", SecretName = "k", ModelPrices = prices }).Errors.Select(e => e.ErrorMessage)];
}
