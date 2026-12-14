// SqlServerAuditOptions.SchemaName and TableName are settable and are interpolated into
// FullyQualifiedTableName as [{SchemaName}].[{TableName}], while the options validator checked only
// ConnectionString -- so a closing bracket in either escaped the quoting on every statement against the
// audit store. These arms bind the validation through the REAL registration and the REAL options
// pipeline: nothing is constructed by hand, so a validator that exists but is not wired fails here.
//
// Startup-time, once per process. The check costs nothing on any per-message path, which is the top rung
// of the project's own cost ladder -- a property enforced once at composition beats the same property
// enforced by an `if` every consumer pays forever.
//
// SAFETY AND LIVENESS, both arms, because the refusing arm alone is satisfied by a validator that rejects
// everything -- and a validator that rejects the shipped defaults would make the package unusable while
// passing a hostile-input test. The accepting arm is what makes the pair discriminating.

using Excalibur.AuditLogging.SqlServer;

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.SqlServer.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "AuditLogging.SqlServer")]
public sealed class SqlServerAuditIdentifierValidationShould
{
	private const string AnyConnectionString = "Server=.;Database=audit;Trusted_Connection=True";

	private static IOptions<SqlServerAuditOptions> Resolve(string schemaName, string tableName)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddSqlServerAuditStore(options =>
		{
			options.ConnectionString = AnyConnectionString;
			options.SchemaName = schemaName;
			options.TableName = tableName;
		});

		var provider = services.BuildServiceProvider();
		return provider.GetRequiredService<IOptions<SqlServerAuditOptions>>();
	}

	[Theory]
	// A closing bracket terminates the [identifier] quoting; everything after it is statement text.
	[InlineData("audit]; DROP TABLE AuditEvents; --", "AuditEvents")]
	[InlineData("audit", "AuditEvents]; DROP TABLE AuditEvents; --")]
	// A dot escapes the schema qualification even without a bracket.
	[InlineData("audit.sys", "AuditEvents")]
	// Whitespace and quotes are equally outside the identifier grammar.
	[InlineData("audit events", "AuditEvents")]
	[InlineData("audit", "Audit\"Events")]
	public void RefuseAnIdentifierThatIsNotLettersDigitsOrUnderscore(string schemaName, string tableName)
	{
		var options = Resolve(schemaName, tableName);

		// Resolution is where IValidateOptions runs, so the throw proves the validator is both present
		// and reached through the real registration.
		var thrown = Should.Throw<OptionsValidationException>(() => _ = options.Value);

		thrown.Message.ShouldContain(
			"letters, digits and underscores",
			Case.Insensitive,
			"the failure must name the restriction, or a consumer cannot tell what to change");
	}

	[Fact]
	public void AcceptTheShippedDefaults()
	{
		// The liveness half. `audit` and `AuditEvents` are this package's own defaults, so a validator
		// that refused them would break every consumer while still passing the arms above.
		var options = Resolve("audit", "AuditEvents");

		var value = options.Value;

		value.SchemaName.ShouldBe("audit");
		value.TableName.ShouldBe("AuditEvents");
		value.FullyQualifiedTableName.ShouldBe("[audit].[AuditEvents]");
	}

	[Fact]
	public void AcceptAnUnderscoredIdentifier()
	{
		// Underscore is inside the grammar, and this arm exists because the obvious wrong fix -- allowing
		// only letters and digits -- passes every arm above and silently breaks the common naming style.
		var options = Resolve("audit_log", "audit_events_2026");

		var value = options.Value;

		value.FullyQualifiedTableName.ShouldBe("[audit_log].[audit_events_2026]");
	}
}
