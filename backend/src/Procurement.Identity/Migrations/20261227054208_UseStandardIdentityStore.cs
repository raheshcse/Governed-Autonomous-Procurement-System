using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Procurement.Identity.Migrations
{
    /// <inheritdoc />
    public partial class UseStandardIdentityStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AspNetUsers",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    IsDisabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    PasswordChangeRequired = table.Column<bool>(type: "INTEGER", nullable: false),
                    UsedCodeHashes = table.Column<string>(type: "TEXT", maxLength: 700, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSignInAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UserName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    NormalizedUserName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Email = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    NormalizedEmail = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    EmailConfirmed = table.Column<bool>(type: "INTEGER", nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: true),
                    SecurityStamp = table.Column<string>(type: "TEXT", nullable: true),
                    ConcurrencyStamp = table.Column<string>(type: "TEXT", nullable: true),
                    PhoneNumber = table.Column<string>(type: "TEXT", nullable: true),
                    PhoneNumberConfirmed = table.Column<bool>(type: "INTEGER", nullable: false),
                    TwoFactorEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    LockoutEnd = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LockoutEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    AccessFailedCount = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AspNetUsers", x => x.Id);
                    table.CheckConstraint("CK_Users_Role", "\"Role\" IS NULL OR \"Role\" IN ('Administrator','Requester','Approver','Auditor')");
                });

            migrationBuilder.CreateTable(
                name: "AspNetUserClaims",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    ClaimType = table.Column<string>(type: "TEXT", nullable: true),
                    ClaimValue = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AspNetUserClaims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AspNetUserClaims_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AspNetUserLogins",
                columns: table => new
                {
                    LoginProvider = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderKey = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderDisplayName = table.Column<string>(type: "TEXT", nullable: true),
                    UserId = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AspNetUserLogins", x => new { x.LoginProvider, x.ProviderKey });
                    table.ForeignKey(
                        name: "FK_AspNetUserLogins_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AspNetUserTokens",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    LoginProvider = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AspNetUserTokens", x => new { x.UserId, x.LoginProvider, x.Name });
                    table.ForeignKey(
                        name: "FK_AspNetUserTokens_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SignInThrottles",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccountKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Failures = table.Column<int>(type: "INTEGER", nullable: false),
                    WindowStartUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    BlockedUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignInThrottles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AspNetUserClaims_UserId",
                table: "AspNetUserClaims",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_AspNetUserLogins_UserId",
                table: "AspNetUserLogins",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_SignInThrottles_AccountKey_Source",
                table: "SignInThrottles",
                columns: new[] { "AccountKey", "Source" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                table: "AspNetUsers",
                column: "NormalizedUserName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                table: "AspNetUsers",
                column: "NormalizedEmail",
                unique: true);

            // Accounts keep their password hash, role, lockout and second factor; scopes, recovery codes, sessions and events stay where they are.
            migrationBuilder.Sql("""
                INSERT INTO "AspNetUsers" ("Id", "Role", "IsDisabled", "PasswordChangeRequired", "UsedCodeHashes", "CreatedAtUtc", "LastSignInAtUtc", "UserName", "NormalizedUserName", "Email", "NormalizedEmail",
                    "EmailConfirmed", "PasswordHash", "SecurityStamp", "ConcurrencyStamp", "PhoneNumber", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnd", "LockoutEnabled", "AccessFailedCount")
                SELECT "Id", "Role", "IsDisabled", "PasswordChangeRequired", "UsedCodeHashes", "CreatedAtUtc", "LastSignInAtUtc", "Email", "NormalizedEmail", "Email", "NormalizedEmail",
                    0, "PasswordHash", "SecurityStamp", "ConcurrencyStamp", NULL, 0, "TwoFactorEnabled", CASE WHEN "LockoutEndUtc" IS NULL THEN NULL ELSE "LockoutEndUtc" || '+00:00' END, 1, "AccessFailedCount"
                FROM "Users";
                """);

            migrationBuilder.Sql("""
                INSERT INTO "AspNetUserTokens" ("UserId", "LoginProvider", "Name", "Value")
                SELECT "Id", '[AspNetUserStore]', 'AuthenticatorKey', "ProtectedAuthenticatorKey" FROM "Users" WHERE "ProtectedAuthenticatorKey" IS NOT NULL;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_AccessGrants_Users_UserId",
                table: "AccessGrants");

            migrationBuilder.AddForeignKey(
                name: "FK_AccessGrants_AspNetUsers_UserId",
                table: "AccessGrants",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.DropForeignKey(
                name: "FK_RecoveryCodes_Users_UserId",
                table: "RecoveryCodes");

            migrationBuilder.AddForeignKey(
                name: "FK_RecoveryCodes_AspNetUsers_UserId",
                table: "RecoveryCodes",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.DropForeignKey(
                name: "FK_Sessions_Users_UserId",
                table: "Sessions");

            migrationBuilder.AddForeignKey(
                name: "FK_Sessions_AspNetUsers_UserId",
                table: "Sessions",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                INSERT INTO "Users" ("Id", "Email", "NormalizedEmail", "PasswordHash", "Role", "IsDisabled", "PasswordChangeRequired", "TwoFactorEnabled", "ProtectedAuthenticatorKey", "UsedCodeHashes",
                    "AccessFailedCount", "LockoutEndUtc", "SecurityStamp", "ConcurrencyStamp", "CreatedAtUtc", "LastSignInAtUtc")
                SELECT u."Id", u."Email", u."NormalizedEmail", u."PasswordHash", u."Role", u."IsDisabled", u."PasswordChangeRequired", u."TwoFactorEnabled",
                    (SELECT t."Value" FROM "AspNetUserTokens" t WHERE t."UserId" = u."Id" AND t."Name" = 'AuthenticatorKey'), u."UsedCodeHashes",
                    u."AccessFailedCount", substr(u."LockoutEnd", 1, length(u."LockoutEnd") - 6), COALESCE(u."SecurityStamp", ''), COALESCE(u."ConcurrencyStamp", ''), u."CreatedAtUtc", u."LastSignInAtUtc"
                FROM "AspNetUsers" u;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_AccessGrants_AspNetUsers_UserId",
                table: "AccessGrants");

            migrationBuilder.AddForeignKey(
                name: "FK_AccessGrants_Users_UserId",
                table: "AccessGrants",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.DropForeignKey(
                name: "FK_RecoveryCodes_AspNetUsers_UserId",
                table: "RecoveryCodes");

            migrationBuilder.AddForeignKey(
                name: "FK_RecoveryCodes_Users_UserId",
                table: "RecoveryCodes",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.DropForeignKey(
                name: "FK_Sessions_AspNetUsers_UserId",
                table: "Sessions");

            migrationBuilder.AddForeignKey(
                name: "FK_Sessions_Users_UserId",
                table: "Sessions",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // The rebuild of the three tables runs after these lines, so the check of references is off for this moment. The tool turns it on again.
            migrationBuilder.Sql("PRAGMA foreign_keys = 0;", suppressTransaction: true);

            migrationBuilder.Sql("""
                DROP TABLE "AspNetUserClaims";
                DROP TABLE "AspNetUserLogins";
                DROP TABLE "AspNetUserTokens";
                DROP TABLE "SignInThrottles";
                DROP TABLE "AspNetUsers";
                """);
        }
    }
}
