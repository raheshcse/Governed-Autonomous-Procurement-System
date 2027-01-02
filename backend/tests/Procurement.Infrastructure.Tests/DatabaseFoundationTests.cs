using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Tests;

/// <summary>
/// Checks that the real migration creates the expected tables and that the database itself
/// enforces our rules (keys, uniqueness, check constraints, delete behaviours, integer money).
/// </summary>
public class DatabaseFoundationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    // ---------- small helpers that run raw SQL so we can look at what is REALLY stored ----------

    private static DbConnection OpenConnection(ProcurementDbContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        return connection;
    }

    private static string? ScalarString(ProcurementDbContext context, string sql)
    {
        var connection = OpenConnection(context);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = command.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private static List<string> StringColumn(ProcurementDbContext context, string sql)
    {
        var connection = OpenConnection(context);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static Dictionary<string, string> ColumnTypes(ProcurementDbContext context, string table)
    {
        var connection = OpenConnection(context);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = command.ExecuteReader();
        var types = new Dictionary<string, string>();
        while (reader.Read())
        {
            // PRAGMA table_info columns: cid, name, type, notnull, dflt_value, pk
            types[reader.GetString(1)] = reader.GetString(2).ToUpperInvariant();
        }

        return types;
    }

    // ---------- schema ----------

    [Fact]
    public void Migration_creates_the_expected_tables()
    {
        using var context = _db.CreateContext();
        var tables = StringColumn(context, "SELECT name FROM sqlite_master WHERE type = 'table'");

        var expected = new[]
        {
            "Suppliers", "ProductCategories", "CategoryAttributeDefinitions", "Products",
            "Orders", "OrderLines", "DemoRoles", "ApprovalRecords", "AuditEvents",
            "SimulatedExecutions", "ChatMessages", "__EFMigrationsHistory",
        };

        foreach (var table in expected)
        {
            Assert.Contains(table, tables);
        }
    }

    [Fact]
    public void Money_columns_are_integer_columns()
    {
        using var context = _db.CreateContext();

        Assert.Equal("INTEGER", ColumnTypes(context, "Products")["UnitPriceCents"]);
        Assert.Equal("INTEGER", ColumnTypes(context, "Orders")["TotalCents"]);
        Assert.Equal("INTEGER", ColumnTypes(context, "OrderLines")["UnitPriceCentsSnapshot"]);
        Assert.Equal("INTEGER", ColumnTypes(context, "OrderLines")["LineTotalCents"]);
        Assert.Equal("INTEGER", ColumnTypes(context, "DemoRoles")["MaxApprovalCents"]);
    }

    [Fact]
    public void A_price_is_really_stored_as_an_integer_number_of_cents()
    {
        using (var context = _db.CreateContext())
        {
            context.Products.Add(TestData.Product(TestData.Category(), TestData.Supplier(), priceCents: 199_999));
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        Assert.Equal("integer", ScalarString(check, "SELECT typeof(\"UnitPriceCents\") FROM \"Products\""));
        Assert.Equal("199999", ScalarString(check, "SELECT \"UnitPriceCents\" FROM \"Products\""));
    }

    [Fact]
    public void Enums_are_stored_as_readable_text()
    {
        using (var context = _db.CreateContext())
        {
            context.Suppliers.Add(TestData.Supplier());
            context.Orders.Add(TestData.Order());
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        Assert.Equal("Approved", ScalarString(check, "SELECT \"ComplianceStatus\" FROM \"Suppliers\""));
        Assert.Equal("Draft", ScalarString(check, "SELECT \"Status\" FROM \"Orders\""));
        Assert.Equal("Human", ScalarString(check, "SELECT \"CreatedByType\" FROM \"Orders\""));
    }

    [Fact]
    public void Product_attributes_are_kept_as_a_json_string()
    {
        const string json = "{\"ram_gb\":16}";
        using (var context = _db.CreateContext())
        {
            var product = TestData.Product(TestData.Category(), TestData.Supplier());
            product.AttributesJson = json;
            context.Products.Add(product);
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        Assert.Equal(json, check.Products.Single().AttributesJson);
        Assert.Equal("text", ScalarString(check, "SELECT typeof(\"AttributesJson\") FROM \"Products\""));
    }

    // ---------- relationships ----------

    [Fact]
    public void A_category_can_have_a_parent()
    {
        using (var context = _db.CreateContext())
        {
            var parent = TestData.Category("IT equipment");
            context.ProductCategories.Add(new ProductCategory { Name = "Laptops", ParentCategory = parent });
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        var child = check.ProductCategories.Include(c => c.ParentCategory).Single(c => c.Name == "Laptops");
        Assert.Equal("IT equipment", child.ParentCategory!.Name);
    }

    [Fact]
    public void Foreign_keys_are_enforced()
    {
        using var context = _db.CreateContext();
        context.Products.Add(new Product
        {
            Sku = "ORPHAN",
            Name = "Orphan",
            CategoryId = 999,
            SupplierId = 999,
            UnitOfMeasure = "each",
            UnitPriceCents = 100,
        });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void Deleting_an_order_deletes_its_lines()
    {
        using (var context = _db.CreateContext())
        {
            var product = TestData.Product(TestData.Category(), TestData.Supplier());
            var order = TestData.Order();
            order.Lines.Add(TestData.Line(product));
            context.Orders.Add(order);
            context.SaveChanges();
        }

        using (var context = _db.CreateContext())
        {
            context.Orders.Remove(context.Orders.Single());
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        Assert.Equal(0, check.OrderLines.Count());
        Assert.Equal(1, check.Products.Count());
    }

    [Fact]
    public void A_product_used_by_an_order_line_cannot_be_deleted()
    {
        using (var context = _db.CreateContext())
        {
            var order = TestData.Order();
            order.Lines.Add(TestData.Line(TestData.Product(TestData.Category(), TestData.Supplier())));
            context.Orders.Add(order);
            context.SaveChanges();
        }

        using var deleting = _db.CreateContext();
        deleting.Products.Remove(deleting.Products.Single());
        Assert.Throws<DbUpdateException>(() => deleting.SaveChanges());
    }

    [Fact]
    public void An_order_with_approval_records_cannot_be_deleted()
    {
        using (var context = _db.CreateContext())
        {
            var order = TestData.Order();
            order.ApprovalRecords.Add(new ApprovalRecord
            {
                OrderVersion = 1,
                ContentHash = "abc",
                Level = 1,
                DemoRole = TestData.Role(),
                Decision = ApprovalDecision.Approved,
            });
            context.Orders.Add(order);
            context.SaveChanges();
        }

        using var deleting = _db.CreateContext();
        deleting.Orders.Remove(deleting.Orders.Single());
        Assert.Throws<DbUpdateException>(() => deleting.SaveChanges());
    }

    [Fact]
    public void An_order_with_audit_events_cannot_be_deleted()
    {
        using (var context = _db.CreateContext())
        {
            var order = TestData.Order();
            context.Orders.Add(order);
            context.SaveChanges();

            context.AuditEvents.Add(new AuditEvent
            {
                ActorType = ActorType.System,
                EventType = "TestEvent",
                Summary = "A test audit event",
                OrderId = order.Id,
            });
            context.SaveChanges();
        }

        using var deleting = _db.CreateContext();
        deleting.Orders.Remove(deleting.Orders.Single());
        Assert.Throws<DbUpdateException>(() => deleting.SaveChanges());
    }

    [Fact]
    public void Deleting_an_order_keeps_its_chat_messages_but_clears_the_link()
    {
        using (var context = _db.CreateContext())
        {
            var order = TestData.Order();
            context.Orders.Add(order);
            // A message belongs to a saved conversation, so the conversation comes first.
            context.AssistantConversations.Add(new AssistantConversation { Id = "conv-1", OwnerUserId = "user-1", CreatedAtUtc = DateTime.UtcNow, LastUpdatedAtUtc = DateTime.UtcNow });
            context.SaveChanges();

            context.ChatMessages.Add(new ChatMessage
            {
                ConversationId = "conv-1",
                Role = ChatMessageRole.User,
                Content = "Hello",
                OrderId = order.Id,
            });
            context.SaveChanges();
        }

        using (var context = _db.CreateContext())
        {
            context.Orders.Remove(context.Orders.Single());
            context.SaveChanges();
        }

        using var check = _db.CreateContext();
        var message = check.ChatMessages.Single();
        Assert.Null(message.OrderId);
    }

    // ---------- uniqueness ----------

    [Fact]
    public void Sku_must_be_unique()
    {
        using (var context = _db.CreateContext())
        {
            context.Products.Add(TestData.Product(TestData.Category(), TestData.Supplier(), sku: "SAME"));
            context.SaveChanges();
        }

        using var second = _db.CreateContext();
        var category = second.ProductCategories.Single();
        var supplier = second.Suppliers.Single();
        second.Products.Add(TestData.Product(category, supplier, sku: "SAME"));
        Assert.Throws<DbUpdateException>(() => second.SaveChanges());
    }

    [Fact]
    public void Order_number_must_be_unique()
    {
        using (var context = _db.CreateContext())
        {
            context.Orders.Add(TestData.Order("PO-DUPLICATE"));
            context.SaveChanges();
        }

        using var second = _db.CreateContext();
        second.Orders.Add(TestData.Order("PO-DUPLICATE"));
        Assert.Throws<DbUpdateException>(() => second.SaveChanges());
    }

    [Fact]
    public void An_attribute_key_must_be_unique_within_a_category()
    {
        using (var context = _db.CreateContext())
        {
            var category = TestData.Category();
            category.AttributeDefinitions.Add(new CategoryAttributeDefinition { Key = "ram_gb", Label = "RAM (GB)", DataType = AttributeDataType.Number });
            context.ProductCategories.Add(category);
            context.SaveChanges();
        }

        using var second = _db.CreateContext();
        var existing = second.ProductCategories.Single();
        second.CategoryAttributeDefinitions.Add(new CategoryAttributeDefinition
        {
            CategoryId = existing.Id,
            Key = "ram_gb",
            Label = "Duplicate",
            DataType = AttributeDataType.Number,
        });
        Assert.Throws<DbUpdateException>(() => second.SaveChanges());
    }

    [Fact]
    public void A_product_can_appear_only_once_per_order()
    {
        using var context = _db.CreateContext();
        var product = TestData.Product(TestData.Category(), TestData.Supplier());
        var order = TestData.Order();
        order.Lines.Add(TestData.Line(product));
        order.Lines.Add(TestData.Line(product));
        context.Orders.Add(order);

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void An_order_can_have_only_one_simulated_execution()
    {
        int orderId;
        using (var context = _db.CreateContext())
        {
            var order = TestData.Order();
            context.Orders.Add(order);
            context.SaveChanges();
            orderId = order.Id;
        }

        using (var first = _db.CreateContext())
        {
            first.SimulatedExecutions.Add(new SimulatedExecution { OrderId = orderId, OrderVersion = 1, SimulationReference = "SIM-1" });
            first.SaveChanges();
        }

        using var second = _db.CreateContext();
        second.SimulatedExecutions.Add(new SimulatedExecution { OrderId = orderId, OrderVersion = 1, SimulationReference = "SIM-2" });
        Assert.Throws<DbUpdateException>(() => second.SaveChanges());
    }

    // ---------- check constraints ----------

    [Fact]
    public void A_negative_price_is_rejected()
    {
        using var context = _db.CreateContext();
        context.Products.Add(TestData.Product(TestData.Category(), TestData.Supplier(), priceCents: -1));
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void Negative_stock_is_rejected()
    {
        using var context = _db.CreateContext();
        var product = TestData.Product(TestData.Category(), TestData.Supplier());
        product.StockQuantity = -5;
        context.Products.Add(product);
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void An_order_line_quantity_must_be_positive()
    {
        using var context = _db.CreateContext();
        var order = TestData.Order();
        order.Lines.Add(TestData.Line(TestData.Product(TestData.Category(), TestData.Supplier()), quantity: 0));
        context.Orders.Add(order);
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void An_order_version_must_be_at_least_one()
    {
        using var context = _db.CreateContext();
        var order = TestData.Order();
        order.Version = 0;
        context.Orders.Add(order);
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }
}
