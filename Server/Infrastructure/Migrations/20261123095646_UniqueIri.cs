using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gaeco.Ontology.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UniqueIri : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ontology_iri",
                table: "ontology",
                column: "iri",
                unique: true,
                filter: "iri <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ontology_iri",
                table: "ontology");
        }
    }
}
