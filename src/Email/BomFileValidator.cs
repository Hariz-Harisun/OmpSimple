using ClosedXML.Excel;

namespace OmpSimple.Email;

public sealed record WorkbookValidationResult(bool IsValid, string? Reason)
{
    public static WorkbookValidationResult Valid() => new(true, null);
    public static WorkbookValidationResult Invalid(string reason) => new(false, reason);
}

public sealed class BomFileValidator
{
    public WorkbookValidationResult Validate(string path, EmailReceiverOptions options)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return WorkbookValidationResult.Invalid("File does not exist");
        if (info.Length <= 0) return WorkbookValidationResult.Invalid("File is empty");
        if (info.Length >= (long)options.MaxFileSizeMb * 1024 * 1024) return WorkbookValidationResult.Invalid("File exceeds configured size limit");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[2];
        if (stream.Read(header) != 2 || header[0] != (byte)'P' || header[1] != (byte)'K')
            return WorkbookValidationResult.Invalid("File is not an XLSX ZIP container");

        try
        {
            using var workbook = new XLWorkbook(path);
            var quote = workbook.Worksheets.FirstOrDefault(sheet => sheet.Name == "LT Quote");
            if (quote is null) return WorkbookValidationResult.Invalid("Sheet 'LT Quote' not found");
            if (workbook.Worksheets.FirstOrDefault(sheet => sheet.Name == "Sheet1") is null) return WorkbookValidationResult.Invalid("Sheet 'Sheet1' not found");
            if ((quote.LastColumnUsed()?.ColumnNumber() ?? 0) < 22) return WorkbookValidationResult.Invalid("LT Quote has fewer than 22 columns");
            if ((quote.LastRowUsed()?.RowNumber() ?? 0) < 2) return WorkbookValidationResult.Invalid("Workbook contains no data rows");
            return WorkbookValidationResult.Valid();
        }
        catch (Exception exception) { return WorkbookValidationResult.Invalid("Workbook could not be opened: " + exception.Message); }
    }
}