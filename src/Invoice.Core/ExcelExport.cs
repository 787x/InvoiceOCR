using ClosedXML.Excel;

namespace Invoice.Core;

public sealed class ExcelExport(Store store, Batch? batch = null)
{
    private const int CellTextLimit = 32767;

    public string Save(Job job, string destination, Action? beforePublish = null)
    {
        job = store.GetJob(job.Id);
        if (!job.Finished) throw new InvalidOperationException("请先处理完任务。");
        if (!string.Equals(Path.GetExtension(destination), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("导出文件扩展名必须为 .xlsx。");
        destination = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".invoice-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("导出路径已被占用。");
            batch?.CheckCurrent(job);
            job = store.GetJob(job.Id);
            var storedRows = store.Rows(job.Id);
            Batch.RequireCurrentOcrRules(storedRows);
            var rows = Batch.RowsForOutput(job, storedRows);
            store.SaveExport(new(job.Id, destination, DateTimeOffset.Now, "开始导出", ""));
            string notice;
            using (var book = new XLWorkbook())
            {
                var qualified = book.AddWorksheet("合格发票");
                Headers(qualified, ["发票号码", "开票日期", "价税合计", "分类"], [25, 16, 18, 28]);
                int current = 1;
                var names = job.Categories.Choices.ToArray();
                var labels = ExportLabels(book, names);
                notice = labels.Count == 0 ? "" : "分类名超过 Excel 单元格的 32767 字符限制，已使用代号。完整名称见“分类名称对照”表。";
                var choices = names.Select(name => labels.GetValueOrDefault(name, name)).ToArray();
                foreach (var row in rows.Where(r => r.IsQualified).OrderBy(r => r.Fields.InvoiceDate).ThenBy(r => r.Id))
                {
                    var f = row.Fields;
                    current++;
                    qualified.Cell(current, 1).Value = f.InvoiceNumber!;
                    qualified.Cell(current, 2).Value = f.InvoiceDate!.Value.ToDateTime(TimeOnly.MinValue);
                    qualified.Cell(current, 3).Value = f.TotalAmount!.Value;
                    WriteText(qualified.Cell(current, 4), names.Contains(row.Category, StringComparer.Ordinal)
                        ? labels.GetValueOrDefault(row.Category, row.Category) : ClassificationSettings.Pending);
                }
                qualified.Column(2).Style.DateFormat.Format = "yyyy-mm-dd";
                qualified.Column(3).Style.NumberFormat.Format = "0.00";
                AddCategorySummary(book, qualified, current, choices);
                var exceptions = new[] { "税号异常", "待 OCR", "识别异常", "重复发票" }
                    .ToDictionary(name => name, name => book.AddWorksheet(name));
                foreach (var sheet in exceptions.Values)
                {
                    Headers(sheet, ["文件名", "当前路径", "发票号码", "实际购买方税号", "目标购买方税号", "状态", "原因", "开票日期", "价税合计", "来源页/帧"],
                        [29, 55, 25, 23, 23, 22, 70, 16, 18, 17]);
                    sheet.Column(8).Style.DateFormat.Format = "yyyy-mm-dd";
                    sheet.Column(9).Style.NumberFormat.Format = "0.00";
                }
                var counts = exceptions.Keys.ToDictionary(x => x, _ => 1);
                var log = book.AddWorksheet("处理日志");
                Headers(log, ["时间", "文件名或记录类型", "原路径或导出路径", "当前路径", "识别来源", "处理状态", "文件操作", "说明", "发票号码", "来源页/帧"],
                    [24, 30, 55, 55, 20, 22, 18, 70, 25, 17]);
                int logRow = 1;
                foreach (var row in rows)
                {
                    if (!row.IsQualified)
                    {
                        string category = row.FileOperationPending ? "识别异常" : row.Validation switch
                        {
                            ValidationState.TaxMismatch => "税号异常",
                            ValidationState.DuplicateFile or ValidationState.DuplicateInvoice or ValidationState.Conflict => "重复发票",
                            _ when row.Automatic?.State is RecognitionState.NeedsOcr or RecognitionState.OcrUnavailable && row.Review is null => "待 OCR",
                            _ => "识别异常"
                        };
                        var sheet = exceptions[category];
                        int line = ++counts[category];
                        Write(sheet, line, row.Name, row.CurrentPath, row.Fields.InvoiceNumber,
                            row.Fields.BuyerTaxId, job.Settings.BuyerTaxId, row.Status, Reason(row));
                        if (row.HasConfirmed(ConfirmedFields.Date) && row.Fields.InvoiceDate is { } date)
                            sheet.Cell(line, 8).Value = date.ToDateTime(TimeOnly.MinValue);
                        if (row.HasConfirmed(ConfirmedFields.Amount) && row.Fields.TotalAmount is { } amount)
                            sheet.Cell(line, 9).Value = amount;
                        sheet.Cell(line, 10).Value = row.SourcePages;
                    }
                    Write(log, ++logRow, (row.Review?.Time ?? row.ReadAt ?? job.Created).ToString("O"), row.Name, row.OriginalPath, row.CurrentPath,
                        row.Source, row.Status, row.MoveLabel, Reason(row), row.Fields.InvoiceNumber, row.SourcePages);
                }
                var byId = rows.ToDictionary(row => row.Id);
                foreach (var operation in store.JobMoves(job.Id))
                {
                    string? status = byId.GetValueOrDefault(operation.RowId)?.Status;
                    Write(log, ++logRow, operation.Time.ToString("O"), operation.Undo ? "撤销改名" : "改名",
                        operation.From, operation.To, "", status, MoveLabel(operation.State), operation.Message);
                }
                foreach (var previous in store.Exports(job.Id).Where(x => x.State != "开始导出"))
                    Write(log, ++logRow, previous.Time.ToString("O"), previous.State, previous.Path, "", "", "", "", previous.Message);
                foreach (var (name, sheet) in exceptions) Filter(sheet, counts[name], 10);
                Filter(log, logRow, 10);
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                created = true;
                book.SaveAs(stream, new SaveOptions { EvaluateFormulasBeforeSaving = true });
                stream.Flush(flushToDisk: true);
            }
            batch?.CheckCurrent(job, refreshCloud: false);
            beforePublish?.Invoke();
            store.Atomic(() =>
            {
                var currentJob = store.GetJob(job.Id);
                if (!currentJob.Finished || Store.Pack(currentJob.Settings) != Store.Pack(job.Settings))
                    throw new IOException("任务设置或核对状态已变化，请完成核对后重新导出。");
                var currentRows = store.Rows(job.Id);
                Batch.RequireCurrentOcrRules(currentRows);
                if (currentRows.Count != storedRows.Count || !currentRows.Zip(storedRows).All(pair =>
                    pair.First.RecoveryProtected == pair.Second.RecoveryProtected && Store.Pack(pair.First) == Store.Pack(pair.Second)))
                    throw new IOException("发票明细或分类已变化，请重新导出。");
                var protectedPaths = store.PendingFilePaths();
                if (rows.Any(row => row.IsQualified && Store.IsProtectedPath(protectedPaths, row.CurrentPath)))
                    throw new IOException("汇总中有文件刚进入待恢复状态，请重新导出。");
                File.Move(temporary, destination, overwrite: false);
                created = false;
                foreach (var row in storedRows) store.SaveRow(row with { Export = ExportState.Exported });
                store.SaveExport(new(job.Id, destination, DateTimeOffset.Now, "已导出", notice));
            });
            return notice;
        }
        catch (Exception ex)
        {
            store.SaveExport(new(job.Id, destination, DateTimeOffset.Now, "导出未确认", ex.Message));
            throw;
        }
        finally
        {
            try { if (created) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<string, string> ExportLabels(XLWorkbook book, string[] names)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = names.Select(Normalize.Width).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IXLWorksheet? sheet = null;
        int number = 0, row = 1;
        foreach (string name in names.Where(n => n.Length > CellTextLimit))
        {
            if (sheet is null)
            {
                sheet = book.AddWorksheet("分类名称对照");
                Headers(sheet, ["分类代号", "分段序号", "完整名称（按序拼接）"], [22, 14, 70]);
            }
            string label;
            do { label = $"超长分类-{++number}"; } while (!used.Add(label));
            labels.Add(name, label);
            int part = 0;
            for (int start = 0; start < name.Length;)
            {
                int end = start + Math.Min(CellTextLimit, name.Length - start);
                if (end < name.Length && char.IsSurrogatePair(name, end - 1)) end--;
                sheet.Cell(++row, 1).Value = label;
                sheet.Cell(row, 2).Value = ++part;
                WriteText(sheet.Cell(row, 3), name[start..end]);
                start = end;
            }
        }
        return labels;
    }

    private static void AddCategorySummary(IXLWorkbook book, IXLWorksheet qualified, int last, string[] choices)
    {
        const string tableName = "QualifiedInvoices";
        // Reserve an empty table row even in an empty export so Excel can accept new entries.
        var table = qualified.Range(1, 1, Math.Max(last, 2), 4).CreateTable(tableName);
        table.ShowTotalsRow = true;
        table.Field(0).TotalsRowLabel = "总金额";
        table.Field(2).TotalsRowFormulaA1 = $"ROUND(SUMIF({tableName}[发票号码],\"<>\",{tableName}[价税合计]),2)";

        // ClosedXML 0.105 resolves cross-sheet structured references against the formula sheet.
        // The totals-row anchor moves with table inserts and keeps the dynamic ranges on the detail sheet.
        int totalsRow = table.TotalsRow().RowNumber();
        string numbers = DataColumn("A"), amounts = DataColumn("C"), categories = DataColumn("D");
        string DataColumn(string column) => $"INDEX('合格发票'!${column}:${column},2):" +
            $"INDEX('合格发票'!${column}:${column},ROW('合格发票'!$A${totalsRow})-1)";

        var summary = book.AddWorksheet("分类汇总");
        Headers(summary, ["分类", "发票数量", "总金额（元）"], [28, 16, 20]);
        summary.Column(3).Style.NumberFormat.Format = "0.00";
        for (int i = 0; i < choices.Length; i++) WriteText(summary.Cell(i + 2, 1), choices[i]);
        int pending = choices.Length + 1, total = pending + 1;
        for (int line = 2; line < pending; line++)
        {
            // Direct text equality treats wildcard and comparison characters as literal text.
            summary.Cell(line, 2).FormulaA1 = $"SUMPRODUCT(({categories}=A{line})*({numbers}<>\"\"))";
            summary.Cell(line, 3).FormulaA1 = $"ROUND(SUMPRODUCT(({categories}=A{line})*({numbers}<>\"\")*{amounts}),2)";
        }
        summary.Cell(total, 1).Value = "总计";
        summary.Cell(total, 2).FormulaA1 = $"SUMPRODUCT(--({numbers}<>\"\"))";
        summary.Cell(total, 3).FormulaA1 = $"ROUND(SUMIF({numbers},\"<>\",{amounts}),2)";
        // Blank and pasted values outside the allowed list also count as pending.
        summary.Cell(pending, 2).FormulaA1 = $"B{total}-SUM(B2:B{pending - 1})";
        summary.Cell(pending, 3).FormulaA1 = $"ROUND(C{total}-SUM(C2:C{pending - 1}),2)";
        summary.Range(total, 1, total, 3).Style.Font.Bold = true;
        book.DefinedNames.Add("InvoiceCategories", summary.Range(2, 1, pending, 1));
        var validation = table.DataRange.Column(4).CreateDataValidation();
        validation.List("=InvoiceCategories", inCellDropdown: true);
        validation.IgnoreBlanks = true;
        validation.ShowErrorMessage = true;
        validation.ErrorTitle = "分类无效";
        validation.ErrorMessage = "请从当前工作簿的分类列表中选择。";
    }

    private static string Reason(InvoiceRow row) =>
        string.Join(" ", new[] { row.RecoveryProtected ? "此路径涉及尚待恢复的文件操作。" : row.Message, row.NameAdvice, row.FileMessage, row.Automatic?.CloudDiagnostic,
            row.DuplicateContentOf is long first ? $"文件内容与任务内记录 #{first} 相同。" : "" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string MoveLabel(MoveState state) => state switch
    {
        MoveState.Pending => "待恢复", MoveState.Renamed => "已重命名", MoveState.Undone => "已撤销", _ => "操作失败"
    };

    private static void Headers(IXLWorksheet sheet, string[] headers, double[] widths)
    {
        Write(sheet, 1, headers);
        var first = sheet.Range(1, 1, 1, headers.Length);
        first.Style.Font.Bold = true;
        first.Style.Font.FontColor = XLColor.White;
        first.Style.Fill.BackgroundColor = XLColor.FromHtml("#224C64");
        sheet.SheetView.FreezeRows(1);
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
    }

    private static void Filter(IXLWorksheet sheet, int last, int columns) => sheet.Range(1, 1, last, columns).SetAutoFilter();

    private static void WriteText(IXLCell cell, string text)
    {
        // ClosedXML consumes one leading apostrophe as Excel's quote prefix.
        if (text.StartsWith('\'')) cell.CreateRichText().AddText(text);
        else cell.Value = text;
    }

    private static void Write(IXLWorksheet sheet, int row, params string?[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (value is null) continue;
            // Setting a string XLCellValue writes text, including strings beginning with '='.
            WriteText(sheet.Cell(row, i + 1), value.Length > CellTextLimit ? value[..CellTextLimit] : value);
        }
    }
}
