using System;
using System.Text;
using System.Text.Json;

namespace SkreetOs;

internal static class ApprovalReview
{
    internal static string Format(JsonElement input)
    {
        var lines = new StringBuilder();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array)
                foreach (var v in e.EnumerateArray()) Walk(v);
            if (e.ValueKind != JsonValueKind.Object) return;
            foreach (var f in e.EnumerateObject())
            {
                if (f.Name is "spreadsheetId" or "spreadsheet_id" or "spreadsheet_url" or "spreadsheetUrl")
                    lines.AppendLine("Spreadsheet  " + f.Value);
                if (f.Name == "range" && f.Value.ValueKind == JsonValueKind.String)
                    lines.AppendLine("Range  " + f.Value);
                if (f.Name == "updateCells" && Util.Has(f.Value, "rows", out var rows) &&
                    rows.ValueKind == JsonValueKind.Array &&
                    (Util.Has(f.Value, "range", out var r) || Util.Has(f.Value, "start", out r)))
                {
                    long y = Util.Num(r,"startRowIndex") + Util.Num(r,"rowIndex") + 1;
                    foreach (var row in rows.EnumerateArray())
                    {
                        long x = Util.Num(r,"startColumnIndex") + Util.Num(r,"columnIndex") + 1;
                        if (Util.Has(row,"values",out var values) && values.ValueKind == JsonValueKind.Array)
                            foreach (var cell in values.EnumerateArray())
                            {
                                var col = "";
                                for (var n = x; n > 0; n = (n - 1) / 26) col = (char)('A' + (n - 1) % 26) + col;
                                if (Util.Has(cell,"userEnteredValue",out var value))
                                    lines.AppendLine($"Sheet {Util.Num(r,"sheetId")}   {col}{y}  →  {value}");
                                x++;
                            }
                        y++;
                    }
                }
                Walk(f.Value);
            }
        }
        Walk(input);
        if (lines.Length > 0) lines.AppendLine().AppendLine("Full request");
        return lines.Append(JsonSerializer.Serialize(input,new JsonSerializerOptions { WriteIndented = true })).ToString();
    }
}
