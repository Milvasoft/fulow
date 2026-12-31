using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Fulow.Application.Dtos.ExportDtos;
using Fulow.Application.Interfaces;
using Fulow.Application.Utils.Constants;
using Fulow.Application.Utils.Extensions;
using Milvasoft.Components.Excel;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions.Localization;
using Milvasoft.Core.Helpers;
using Milvasoft.Core.Utils.Constants;
using Milvasoft.Interception.Interceptors.Response;
using System.Reflection;
using System.Text.Json;

namespace Fulow.Infrastructure.Services;

/// <summary>
/// Used to export data.
/// </summary>
/// <param name="serviceProvider"></param>
public class ExportService(IServiceProvider serviceProvider) : IExportService
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly IMilvaLocalizer _localizer = serviceProvider.GetService<IMilvaLocalizer>();
    private readonly IHttpContextAccessor _httpContextAccessor = serviceProvider.GetService<IHttpContextAccessor>();
    private readonly IMediator _mediator = serviceProvider.GetService<IMediator>();
    private readonly IExcelExporter _excelExporter = serviceProvider.GetService<IExcelExporter>();

    /// <summary>
    /// Dynamically creates an excel file according to the export type.
    /// </summary>
    /// <param name="request"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<Response<ExportResult>> DynamicExportToExcelAsync(ExportRequest request, CancellationToken cancellationToken)
    {
        if (!request.IsValid())
            return Response<ExportResult>.Error(null, MessageKey.InvalidParameterException);

        _httpContextAccessor.HttpContext.ThrowIfCurrentUserNotAuthorized(request.GetRequiredPermissions());

        var query = request.ListRequest == null
            ? Activator.CreateInstance(request.GetQueryType())
            : JsonSerializer.Deserialize(JsonSerializer.Serialize(request.ListRequest), request.GetQueryType());

        var queryResponse = await _mediator.Send(query, cancellationToken);

        var fileName = _localizer[$"ExportType.{request.ExportType}"];

        var excelStream = ExportToExcel((IHasMetadata)queryResponse, fileName);

        if (excelStream == null)
            return Response<ExportResult>.Error(null, MessageKey.NoDataToExport);

        var fileNameWithExtension = $"{fileName}_{DateTime.UtcNow:dd-MM-yyyy-HH-mm}.xlsx";

        var exportDto = new ExportResult
        {
            FileStream = excelStream,
            MimeType = FileHelper.MimeTypeHelper.GetMimeType(fileNameWithExtension),
            FileName = FileHelper.GetFileName(fileNameWithExtension)
        };

        return Response<ExportResult>.Success(exportDto);
    }

    /// <summary>
    /// Exports the data to excel.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="response"></param>
    /// <param name="pageName"></param>
    /// <returns></returns>
    public MemoryStream ExportToExcel<T>(ListResponse<T> response, string pageName = null) where T : class => ExportToExcel(hasMetadataResponse: response, pageName);

    /// <summary>
    /// Exports the data to excel.
    /// </summary>
    /// <param name="hasMetadataResponse"></param>
    /// <param name="pageName"></param>
    /// <returns></returns>
    public MemoryStream ExportToExcel(IHasMetadata hasMetadataResponse, string pageName = null)
    {
        _httpContextAccessor.HttpContext.Request.Headers.Remove(GlobalConstant.GenerateMetadataHeaderKey);
        _httpContextAccessor.HttpContext.Request.Headers.TryAdd(GlobalConstant.GenerateMetadataHeaderKey, "true");

        var generator = new ResponseMetadataGenerator(_serviceProvider);
        generator.GenerateMetadata(hasMetadataResponse);

        _httpContextAccessor.HttpContext.Request.Headers.Remove(GlobalConstant.GenerateMetadataHeaderKey);

        // The row type is only known at runtime.
        return Export((dynamic)hasMetadataResponse, pageName);
    }

    private MemoryStream Export<T>(Response<List<T>> response, string sheetName)
    {
        if (response.Data is not { Count: > 0 })
            return null;

        // The default value stands in for a display format without a value, not for every empty cell. Decimals never use their display format.
        foreach (var metadata in response.Metadatas.Where(m => string.IsNullOrWhiteSpace(m.DisplayFormat) || IsDecimal<T>(m.Name)))
            metadata.DefaultValue = null;

        var options = new ExcelExportOptions
        {
            SheetName = sheetName,
            WriteValuesAsText = true,
            ColumnWidthSampleSize = int.MaxValue,
            MaxRowCount = int.MaxValue
        };

        options.ExcludedProperties.Add(EntityPropertyNames.Id);

        return _excelExporter.Export(new ListResponse<T> { Data = response.Data, Metadatas = response.Metadatas }, options);
    }

    private static bool IsDecimal<T>(string propertyName)
    {
        var propertyType = typeof(T).GetProperty(propertyName, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance)?.PropertyType;

        return propertyType == typeof(decimal) || propertyType == typeof(decimal?);
    }
}
