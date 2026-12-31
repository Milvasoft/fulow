using ClosedXML.Excel;
using FluentAssertions;
using Fulow.Application.Dtos.UserDtos;
using Fulow.Application.Interfaces;
using Fulow.Application.Utils.Constants;
using Fulow.Domain.Enums;
using Fulow.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Milvasoft.Attributes.Annotations;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions.Localization;
using Milvasoft.Types.Classes;
using Moq;
using StackExchange.Redis;
using System.ComponentModel;

namespace Fulow.UnitTests.InfrastructureTests;

/// <summary>
/// The workbook an export creates: the columns, the texts and the formats of the cells.
/// </summary>
[Trait("Infrastructure Unit Tests", "Excel export.")]
public class ExportServiceTests
{
    private static readonly DateTime _date = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private readonly DefaultHttpContext _httpContext = new();

    [Fact]
    public void Export_ShouldWriteTheVisiblePropertiesInTheirOrder_WithoutTheId()
    {
        var sheet = Export([new ExportRow()]);

        Row(sheet, 1).Should().Equal("Name", "Note", "Owner", "Price", "Amount", "Discount", "CreatedAt", "DeletedAt", "ChangedAt", "IsActive", "Type", "Label", "Tag", "CreatorUserName");
        sheet.Row(1).CellsUsed().Should().OnlyContain(cell => cell.Style.Font.Bold && cell.Style.Fill.BackgroundColor.Equals(XLColor.LightGray));
        sheet.Name.Should().Be("Sheet1");
    }

    [Fact]
    public void Export_ShouldWriteEveryValueAsText()
    {
        var row = new ExportRow
        {
            Id = 7,
            Name = "First",
            Note = "note",
            Owner = new ExportOwner { Name = "Owner" },
            Price = 1234.5m,
            Amount = 10.25m,
            Discount = 3.5m,
            CreatedAt = _date,
            DeletedAt = _date,
            ChangedAt = new DateTimeOffset(_date),
            IsActive = true,
            Type = AuditOutcome.Failed,
            Tag = "tag",
            CreatorUserName = "creator"
        };

        var sheet = Export([row]);

        Row(sheet, 2).Should().Equal("First",
                                     "note",
                                     "Owner",
                                     row.Price.ToString(),
                                     row.Amount.ToString(),
                                     row.Discount.ToString(),
                                     row.CreatedAt.ToString(),
                                     row.DeletedAt.ToString(),
                                     row.ChangedAt.ToString(),
                                     row.IsActive.ToString(),
                                     row.Type.ToString(),
                                     "First / Owner (tag)",
                                     "tag",
                                     "creator");
        sheet.Row(2).CellsUsed().Should().OnlyContain(cell => cell.DataType == XLDataType.Text);
    }

    [Fact]
    public void Export_ShouldWriteTheDefaultValueOnlyForADisplayFormatWithoutValue()
    {
        var cells = Row(Export([new ExportRow { Name = "First" }]), 2);

        // "Note" and the decimals have a default value too, but no display format that is used.
        cells[1].Should().BeEmpty();
        cells[2].Should().Be("-");
        cells[3].Should().Be("0");
        cells[5].Should().BeEmpty();
        cells[7].Should().BeEmpty();
        cells[11].Should().Be("?");
    }

    [Fact]
    public void Export_ShouldFormatTheDateColumns()
    {
        var sheet = Export([new ExportRow { CreatedAt = _date, DeletedAt = _date, ChangedAt = new DateTimeOffset(_date) }]);

        for (var column = 7; column <= 9; column++)
            sheet.Cell(2, column).Style.NumberFormat.Format.Should().Be("yyyy-MM-dd HH:mm:ss");

        sheet.Cell(2, 1).Style.NumberFormat.Format.Should().BeEmpty();
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+90 555 000 00 00")]
    [InlineData("-5")]
    [InlineData("@name")]
    [InlineData("007")]
    public void Export_ShouldNotTurnATextIntoAFormulaOrANumber(string text)
    {
        var cell = Export([new ExportRow { Name = text }]).Cell(2, 1);

        cell.HasFormula.Should().BeFalse();
        cell.DataType.Should().Be(XLDataType.Text);
        cell.GetString().Should().Be(text);
    }

    [Fact]
    public void Export_ShouldWriteEveryRowAndNameTheSheet()
    {
        var rows = Enumerable.Range(1, 250).Select(i => new ExportRow { Id = i, Name = $"Row {i}" }).ToList();

        var sheet = Export(rows, "Exports");

        sheet.Name.Should().Be("Exports");
        sheet.LastRowUsed().RowNumber().Should().Be(251);
        sheet.Cell(251, 1).GetString().Should().Be("Row 250");
    }

    [Fact]
    public void Export_ShouldWriteTheUserList()
    {
        // The only list the application exports.
        var sheet = Export([new UserListDto { Id = 1, UserName = "root", Email = "root@test.local", Name = "Root", Surname = "User" }], "Users");

        Row(sheet, 1).Should().Equal("UserName", "Email", "Name", "Surname");
        Row(sheet, 2).Should().Equal("root", "root@test.local", "Root", "User");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Export_ShouldReturnNull_WhenThereIsNoData(bool empty)
    {
        using var serviceProvider = CreateServices();
        using var scope = serviceProvider.CreateScope();

        var stream = scope.ServiceProvider.GetRequiredService<IExportService>().ExportToExcel(ListResponse<ExportRow>.Success(empty ? [] : null));

        stream.Should().BeNull();
        _httpContext.Request.Headers.Should().NotContainKey(GlobalConstant.GenerateMetadataHeaderKey);
    }

    private IXLWorksheet Export<T>(List<T> rows, string pageName = null) where T : class
    {
        using var serviceProvider = CreateServices();
        using var scope = serviceProvider.CreateScope();

        using var stream = scope.ServiceProvider.GetRequiredService<IExportService>().ExportToExcel(ListResponse<T>.Success(rows), pageName);

        stream.Position.Should().Be(0);
        _httpContext.Request.Headers.Should().NotContainKey(GlobalConstant.GenerateMetadataHeaderKey);

        return new XLWorkbook(stream).Worksheets.Single();
    }

    private static List<string> Row(IXLWorksheet sheet, int row)
        => [.. Enumerable.Range(1, sheet.LastColumnUsed().ColumnNumber()).Select(column => sheet.Cell(row, column).GetString())];

    /// <summary>
    /// The infrastructure services as the application registers them (committed appsettings, no reachable database or Redis).
    /// </summary>
    private ServiceProvider CreateServices()
    {
        var configuration = new ConfigurationManager();

        configuration.AddJsonFile(Path.Combine(ApiFolder(), "appsettings.json"));

        var localizer = new Mock<IMilvaLocalizer>();

        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedValue(key, key, false));

        var services = new ServiceCollection();

        // Registered first: the caching registration connects to Redis only when there is no multiplexer.
        services.AddSingleton(Mock.Of<IConnectionMultiplexer>());
        services.AddLogging();
        services.AddInfrastructureServices(configuration);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = _httpContext });
        services.AddSingleton(localizer.Object);

        return services.BuildServiceProvider();
    }

    private static string ApiFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Fulow.slnx")))
            directory = directory.Parent;

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root (Fulow.slnx) not found."), "src", "Fulow.Api");
    }

    public class ExportRowBase
    {
        public int Id { get; set; }

        public string CreatorUserName { get; set; }
    }

    public class ExportRow : ExportRowBase
    {
        public string Name { get; set; }

        [ClientDefaultValue("-")]
        public string Note { get; set; }

        [DisplayFormat("{owner.name}")]
        [ClientDefaultValue("-")]
        public ExportOwner Owner { get; set; }

        public decimal Price { get; set; }

        [DisplayFormat("{amount} $")]
        public decimal Amount { get; set; }

        [DisplayFormat("{discount} %")]
        [ClientDefaultValue("-")]
        public decimal? Discount { get; set; }

        public DateTime CreatedAt { get; set; }

        public DateTime? DeletedAt { get; set; }

        public DateTimeOffset? ChangedAt { get; set; }

        [Browsable(false)]
        public string Hidden { get; set; } = "hidden";

        public bool IsActive { get; set; }

        public AuditOutcome Type { get; set; }

        [DisplayFormat("{name} / {owner.name} ({tag})")]
        [ClientDefaultValue("?")]
        public string Label { get; set; }

        public string Tag { get; set; }
    }

    public class ExportOwner
    {
        public string Name { get; set; }
    }
}
