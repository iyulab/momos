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

    [Theory]
    [InlineData("INSERT INTO [dbo].[Order] ([Id]) VALUES (1)", true)]
    [InlineData("insert into Order(Id) values (1)", true)]
    [InlineData("INSERT INTO [OrderItem] ([Id]) VALUES (1)", false)]
    [InlineData("db.Orders.Add(order);", true)]
    [InlineData("db.AddAsync(new Order { No = 1 });", true)]
    [InlineData("db.Add(new OrderItem());", false)]
    [InlineData("INSERT INTO Order VALUES (1); await client.PostAsync(\"/orders\", body);", false)]
    [InlineData("dotnet test --filter OrderTwice", false)]
    public void ATestThatStoresTheRecordOnlyByItself_IsTold(string script, bool only)
    {
        Assert.Equal(only, StoringCall.OnlyWritesItself(script, "Order"));
        Assert.Equal(only, StoringCall.OnlyWritesItself(script, "dbo.Order"));
    }

    [Theory]
    [InlineData("- row: Kim  3\n- row: Kim 3", true, true, "Kim 3")]
    [InlineData("- row: Kim 3", false, true, "Kim 3")]
    [InlineData("- row [ref=e1]:\n- gridcell \"Kim\" [ref=e2]\n- gridcell \"3\" [ref=e3]\n- row [ref=e4]:\n- gridcell \"Kim\" [ref=e5]\n- gridcell \"3\" [ref=e6]", true, true, "Kim | 3")]
    [InlineData("- gridcell \"Kim\"\n- gridcell \"3\"\n- gridcell \"Kim\"\n- gridcell \"4\"", false, true, "Kim 3")]
    [InlineData("{\"ids\":[\"a1\",\"b2\"]}", true, true, "a1", "b2")]
    [InlineData("{\"ids\":[\"a1\",\"b2\"]}", false, true, "a1", "c3")]
    [InlineData("{\"ids\":[\"a1\"]}", false, true, "a1", " a1 ")]
    [InlineData("quantity -5", true, false, "-5")]
    public void ASecondRecord_IsShownByBoth_OrByTheSameWordsTwice(string output, bool shown, bool twice, params string[] records) =>
        Assert.Equal(shown, StoringCall.Shows(output, records, twice));
}
