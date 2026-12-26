using Momos.Worker.Inspection;

namespace Momos.Worker.Tests.Inspection;

public sealed class StoringCallTests
{
    [Theory]
    [InlineData("POST /$data/OrderItems", "/$data/OrderItems")]
    [InlineData("/orders", "/orders")]
    [InlineData("POST http://localhost:5173/$data/Orders", "/$data/Orders")]
    [InlineData("the intake endpoint (/api/orders/intake), sent twice.", "/api/orders/intake")]
    [InlineData("client.PostAsync(\"/orders\", order)", "/orders")]
    [InlineData("PUT /orders/{id}", "/orders/")]
    [InlineData(" OrderNumbering.GenerateAsync ", "OrderNumbering.GenerateAsync")]
    [InlineData("shop/orders.py import", "shop/orders.py import")]
    public void TheAddress_IsWhatStandsInTheTest(string storedBy, string inTest) => Assert.Equal(inTest, StoringCall.InTest(storedBy));
}
