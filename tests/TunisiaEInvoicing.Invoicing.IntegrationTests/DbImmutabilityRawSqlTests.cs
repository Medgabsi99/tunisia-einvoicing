namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System.Data;
using Npgsql;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class DbImmutabilityRawSqlTests
{
    private readonly PostgresFixture _fixture;

    public DbImmutabilityRawSqlTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task DraftInvoice_CanBeEditedAndDeleted()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var lineId = Guid.NewGuid();

        // 1. Insert Draft invoice (status = 1)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @tenantId, 1, 1, '2026-09-01', '1234567/A/A/M/000',
    'Draft Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Insert line on draft invoice (Succeeds)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoice_lines (
    id, invoice_id, description, quantity, unit_price_excl_tax, vat_rate, tenant_id
) VALUES (
    @lineId, @invId, 'Test Draft Item', 1.000, 100.000, 0.1900, @tenantId
);";
            cmd.Parameters.AddWithValue("@lineId", lineId);
            cmd.Parameters.AddWithValue("@invId", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 3. Update line on draft invoice (Succeeds)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoice_lines SET quantity = 2.000 WHERE id = @lineId;";
            cmd.Parameters.AddWithValue("@lineId", lineId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 4. Update draft invoice business totals (Succeeds)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoices SET total_excl_tax = 200.000, total_payable = 239.000 WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 5. Delete line and draft invoice (Succeeds)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"DELETE FROM invoicing.invoice_lines WHERE id = @lineId; DELETE FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@lineId", lineId);
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task LegalLifecycleTransitions_Succeed()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // 1. Insert Draft (1)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @tenantId, 1, 1, '2026-09-01', '1234567/A/A/M/000',
    'Lifecycle Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Draft (1) -> Issued (2)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 2,
    number = 'FAC-2026-000099',
    issued_at = NOW(),
    content_hash = '1122334455667788990011223344556677889900112233445566778899001122'
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 3. Issued (2) -> Signed (3)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 3,
    signed_document_bytes = '\x01020304',
    signed_at = NOW()
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 4. Signed (3) -> Submitted (4)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 4,
    submitted_at = NOW()
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 5. Submitted (4) -> Registered (5)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 5,
    ttn_reference = 'TTN-REF-123456',
    ttn_countersigned_bytes = '\x05060708',
    seal_payload = '\x090a0b0c',
    registered_at = NOW()
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task TamperWithTotals_OnIssuedInvoice_ThrowsPostgresException()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // Seed an Issued invoice
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at
) VALUES (
    @id, @tenantId, 1, 2, 'FAC-2026-000100', '2026-09-01', '1234567/A/A/M/000',
    'Tamper Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, '1122334455667788990011223344556677889900112233445566778899001122', NOW()
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Attempt to tamper with total_payable
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoices SET total_payable = 999.000 WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot modify sealed business columns", ex.Message);
        }
    }

    [Theory]
    [InlineData("SET total_excl_tax = NULL")]
    [InlineData("SET total_excl_tax = 250.000")]
    [InlineData("SET total_payable = NULL")]
    [InlineData("SET total_payable = 250.000")]
    [InlineData("SET line_results = NULL")]
    [InlineData("SET line_results = '[{\"tampered\":true}]'::jsonb")]
    [InlineData("SET vat_summaries = NULL")]
    [InlineData("SET vat_summaries = '[{\"tampered\":true}]'::jsonb")]
    [InlineData("SET customer_matricule_fiscal = NULL")]
    [InlineData("SET customer_matricule_fiscal = '7654321/B/B/M/000'")]
    [InlineData("SET supplier_legal_name = 'Tamper Legal SARL'")]
    [InlineData("SET supplier_address = 'Tamper Address'")]
    public async Task TamperBusinessColumns_OnIssuedInvoice_ThrowsPostgresException(string setClause)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, customer_matricule_fiscal, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at
) VALUES (
    @id, @tenantId, 1, 2, 'FAC-2026-000199', '2026-09-01', '1234567/A/A/M/000',
    'Tamper Client', 'Tunis', '1234567/A/A/M/000', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, '1122334455667788990011223344556677889900112233445566778899001122', NOW()
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"UPDATE invoicing.invoices {setClause} WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot modify sealed business columns", ex.Message);
        }
    }

    [Fact]
    public async Task DraftInvoice_CanUpdateSupplierLegalNameAndAddress()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    supplier_legal_name, supplier_address,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @tenantId, 1, 1, '2026-09-01', '1234567/A/A/M/000',
    'Initial Supplier SARL', 'Initial Supplier Address',
    'Draft Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices
SET supplier_legal_name = 'Updated Supplier SARL',
    supplier_address = 'Updated Supplier Address'
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            var rows = await cmd.ExecuteNonQueryAsync();
            Assert.Equal(1, rows);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT supplier_legal_name, supplier_address FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Updated Supplier SARL", reader.GetString(0));
            Assert.Equal("Updated Supplier Address", reader.GetString(1));
        }
    }

    [Theory]
    [InlineData(2, "supplier_legal_name", "Tampered Legal")]
    [InlineData(2, "supplier_address", "Tampered Address")]
    [InlineData(3, "supplier_legal_name", "Tampered Legal")]
    [InlineData(3, "supplier_address", "Tampered Address")]
    [InlineData(4, "supplier_legal_name", "Tampered Legal")]
    [InlineData(4, "supplier_address", "Tampered Address")]
    [InlineData(5, "supplier_legal_name", "Tampered Legal")]
    [InlineData(5, "supplier_address", "Tampered Address")]
    [InlineData(6, "supplier_legal_name", "Tampered Legal")]
    [InlineData(6, "supplier_address", "Tampered Address")]
    public async Task SupplierLegalNameAndAddress_OnNonDraftInvoice_ThrowsPostgresException(
        int status,
        string columnName,
        string newValue)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    supplier_legal_name, supplier_address,
    customer_name, customer_address, customer_matricule_fiscal, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at,
    ttn_reference, ttn_countersigned_bytes, seal_payload, registered_at
) VALUES (
    @id, @tenantId, 1, @status, @number, '2026-09-01', '1234567/A/A/M/000',
    'Sealed Supplier Legal', 'Sealed Supplier Address',
    'Tamper Client', 'Tunis', '7654321/B/B/M/000', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, '1122334455667788990011223344556677889900112233445566778899001122', NOW(),
    'TTN-REF-SEED', '\x05060708', '\x090a0b0c', NOW()
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            cmd.Parameters.AddWithValue("@status", (short)status);
            cmd.Parameters.AddWithValue("@number", $"FAC-2026-{Random.Shared.Next(100000, 999999)}");
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"UPDATE invoicing.invoices SET {columnName} = @val WHERE id = @id;";
            cmd.Parameters.AddWithValue("@val", newValue);
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot modify sealed business columns", ex.Message);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT supplier_legal_name, supplier_address FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Sealed Supplier Legal", reader.GetString(0));
            Assert.Equal("Sealed Supplier Address", reader.GetString(1));
        }
    }

    [Fact]
    public async Task DeleteIssuedInvoice_ThrowsPostgresException()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at
) VALUES (
    @id, @tenantId, 1, 2, 'FAC-2026-000101', '2026-09-01', '1234567/A/A/M/000',
    'Delete Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, '1122334455667788990011223344556677889900112233445566778899001122', NOW()
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"DELETE FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot delete non-draft invoice", ex.Message);
        }
    }

    [Fact]
    public async Task OverwriteWriteOnceColumn_ThrowsPostgresException()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // Create Signed invoice with signed_document_bytes populated
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at, signed_document_bytes, signed_at
) VALUES (
    @id, @tenantId, 1, 3, 'FAC-2026-000102', '2026-09-01', '1234567/A/A/M/000',
    'WriteOnce Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, '1122334455667788990011223344556677889900112233445566778899001122',
    NOW(), '\x01020304', NOW()
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Attempt to overwrite signed_document_bytes with different bytes
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoices SET signed_document_bytes = '\x99999999' WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot overwrite signed_document_bytes", ex.Message);
        }

        // Attempt to clear signed_document_bytes to NULL after signing must also be rejected
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoices SET signed_document_bytes = NULL WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot overwrite signed_document_bytes", ex.Message);
        }
    }

    [Fact]
    public async Task IllegalStatusJump_ThrowsPostgresException()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // Draft invoice
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @tenantId, 1, 1, '2026-09-01', '1234567/A/A/M/000',
    'Jump Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Try to jump from Draft(1) directly to Submitted(4) or Registered(5)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoices SET status = 5 WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Illegal status transition", ex.Message);
        }
    }

    [Fact]
    public async Task ModifyLinesOnNonDraftInvoice_ThrowsPostgresException()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var invoiceId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var lineId = Guid.NewGuid();

        // 1. Create draft invoice and line
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @tenantId, 1, 1, '2026-09-01', '1234567/A/A/M/000',
    'Line Client', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb
);
INSERT INTO invoicing.invoice_lines (
    id, invoice_id, description, quantity, unit_price_excl_tax, vat_rate, tenant_id
) VALUES (
    @lineId, @id, 'Line 1', 1.000, 100.000, 0.1900, @tenantId
);";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@lineId", lineId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Transition invoice to Issued (status = 2)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 2,
    number = 'FAC-2026-000103',
    issued_at = NOW(),
    content_hash = '1122334455667788990011223344556677889900112233445566778899001122'
WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 3. Attempting to INSERT a line for an Issued invoice FAILS
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoice_lines (
    id, invoice_id, description, quantity, unit_price_excl_tax, vat_rate, tenant_id
) VALUES (
    @newLineId, @id, 'Late item', 1.000, 50.000, 0.1900, @tenantId
);";
            cmd.Parameters.AddWithValue("@newLineId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot INSERT invoice_lines for non-draft parent invoice", ex.Message);
        }

        // 4. Attempting to UPDATE an existing line on Issued invoice FAILS
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE invoicing.invoice_lines SET quantity = 5.000 WHERE id = @lineId;";
            cmd.Parameters.AddWithValue("@lineId", lineId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot UPDATE invoice_lines for non-draft parent invoice", ex.Message);
        }

        // 5. Attempting to DELETE a line from an Issued invoice FAILS
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"DELETE FROM invoicing.invoice_lines WHERE id = @lineId;";
            cmd.Parameters.AddWithValue("@lineId", lineId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot DELETE invoice_lines for non-draft parent invoice", ex.Message);
        }
    }

    [Fact]
    public async Task AuditLogs_AppendOnlyTrigger_RejectsUpdateAndDelete()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        var auditId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        // 1. Insert audit log succeeds
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO audit.audit_logs (id, tenant_id, entity_type, entity_id, action, details, created_at)
VALUES (@id, @tenantId, 'Invoice', 'INV-123', 'Created', 'Initial creation', NOW());";
            cmd.Parameters.AddWithValue("@id", auditId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. UPDATE fails
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE audit.audit_logs SET action = 'Tampered' WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", auditId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("audit_logs table is append-only", ex.Message);
        }

        // 3. DELETE fails
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"DELETE FROM audit.audit_logs WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", auditId);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("audit_logs table is append-only", ex.Message);
        }
    }
}
