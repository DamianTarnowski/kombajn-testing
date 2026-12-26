using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

[DbContext(typeof(BookingContext))]
[Migration(InitialReservations.MigrationId)]
public sealed class InitialReservations : Migration
{
    public const string MigrationId = "20261226000000_InitialReservations";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "reservations",
            columns: table => new { id = table.Column<int>(type: "integer", nullable: false) },
            constraints: table => table.PrimaryKey("PK_reservations", row => row.id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "reservations");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        InitialModel.Configure(modelBuilder);
}

[DbContext(typeof(BookingContext))]
public sealed class BookingSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) =>
        InitialModel.Configure(modelBuilder);
}

// This is the model for the first migration. Keep it independent of the current DbContext mapping.
internal static class InitialModel
{
    internal static void Configure(ModelBuilder builder)
    {
        builder.HasAnnotation("Relational:MaxIdentifierLength", 63);
        builder.Entity("Reservation", entity =>
        {
            entity.Property<int>("Id").ValueGeneratedNever().HasColumnType("integer").HasColumnName("id");
            entity.HasKey("Id");
            entity.ToTable("reservations");
        });
    }
}
