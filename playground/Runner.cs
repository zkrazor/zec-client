using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZecPlayground;

internal enum Check { Build, Test, Proof }

internal record Input(bool Lean, string Source, string Symbol, string Cases)
{
    internal static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static Input Example(bool lean) => lean
        ? new(true, Resource("Review.lean").Replace("#print axioms conserved\n\n", ""), "conserved", "")
        : new(false, Resource("change.rt"), "reviewed",
            "3000000 2000000 2000 2000 = 998000\n3000000 2000000 1999 2000 = 0\n2002001 2000000 2000 2000 = 1");

    internal string Identifier()
    {
        if (!Regex.IsMatch(Symbol, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Name a single declaration with an ASCII identifier.");
        return Symbol;
    }

    // Each row is a concrete u64 example checked as an extra source contract.
    private string Examples()
    {
        var target = Identifier();
        int i = 0;
        var tests = new StringBuilder();
        foreach (var row in Cases.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] values = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (++i > 16 || values.Length is < 3 or > 10 || values[^2] != "=" ||
                !values[..^2].Append(values[^1]).All(x => ulong.TryParse(x, NumberStyles.None,
                    CultureInfo.InvariantCulture, out _)))
                throw new InvalidDataException("Use up to 16 rows like 20 10 1 = 9. Enter one to eight u64 arguments.");
            tests.Append($"\nfn playground_case_{i}(seed: u64) -> u64\n" +
                $"    ensures expected_{i} {{ result == {values[^1]} }}\n" +
                $"{{ {target}({string.Join(", ", values[..^2])}) }}\n");
        }
        if (i == 0) throw new InvalidDataException("Add a test row first.");
        return tests.ToString();
    }

    internal (string, string) Prepare(Check check, string scratch)
    {
        if (string.IsNullOrWhiteSpace(Source) || Encoding.UTF8.GetByteCount(Source) > 65536 ||
            Source.Contains('\0') || Cases.Length > 4096)
            throw new InvalidDataException("Enter a nonempty source up to 64 KiB. Cases have a 4096 character limit.");
        if (Lean)
        {
            const string flags = "-j1 -DwarningAsError=true -E hasSorry ";
            if (check == Check.Test) return (Source, flags + "--run Model.lean");
            if (check == Check.Proof)
            {
                _ = Identifier();
                return (Source, flags + $"--json -o \"{scratch}\\Model.olean\"");
            }
            return (Source, flags + "--json Model.lean");
        }
        if (check == Check.Proof) return (Source, "prove model.rt");
        return (Source + (check == Check.Test ? Examples() : ""),
            $"build model.rt --require-proofs --deny-assumptions -o \"{scratch}\\model.so\"");
    }
}

internal static class Runner
{
    private static (bool HasWarningOrError, string Formatted, List<(string Severity, string Data, int Line, int Col, int EndLine, int EndCol)> Messages)
        ParseLeanJson(string raw)
    {
        var messages = new List<(string Severity, string Data, int Line, int Col, int EndLine, int EndCol)>();
        var output = new StringBuilder();
        bool bad = false;
        foreach (var rawLine in raw.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith('{'))
            {
                output.AppendLine(line);
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string severity = root.TryGetProperty("severity", out var sev) ? sev.GetString() ?? "" : "";
                string data = root.TryGetProperty("data", out var dat) ? dat.GetString() ?? "" : "";
                string file = root.TryGetProperty("fileName", out var fn) ? fn.GetString() ?? "" : "";
                int posLine = 0, posCol = 0, endLine = 0, endCol = 0;
                if (root.TryGetProperty("pos", out var pos) && pos.ValueKind == JsonValueKind.Object)
                {
                    posLine = pos.TryGetProperty("line", out var l) ? l.GetInt32() : 0;
                    posCol = pos.TryGetProperty("column", out var c) ? c.GetInt32() : 0;
                }
                if (root.TryGetProperty("endPos", out var end) && end.ValueKind == JsonValueKind.Object)
                {
                    endLine = end.TryGetProperty("line", out var l) ? l.GetInt32() : 0;
                    endCol = end.TryGetProperty("column", out var c) ? c.GetInt32() : 0;
                }
                if (severity is "warning" or "error") bad = true;
                messages.Add((severity, data, posLine, posCol, endLine, endCol));
                if (severity == "information") output.AppendLine(data);
                else output.AppendLine($"{file}:{posLine}:{posCol}: {severity}: {data}");
            }
            catch (JsonException)
            {
                bad = true;
                output.AppendLine(line);
            }
        }
        return (bad, output.ToString().TrimEnd(), messages);
    }

    internal static Isolation.Result Execute(CompilerSet tools, Input input, Check check, CancellationToken stop)
    {
        if (!tools.Verified) throw new InvalidOperationException("Check the toolchain first.");
        using var token = CancellationTokenSource.CreateLinkedTokenSource(stop, tools.Changed);
        token.Token.ThrowIfCancellationRequested();
        using var pinned = tools.PinVerifiedExecutable(input.Lean);
        using var isolation = new Isolation();
        var scratch = isolation.Scratch();
        var (source, command) = input.Prepare(check, scratch);
        var folder = Directory.CreateTempSubdirectory("ZecProof-");
        try
        {
            isolation.ReadOnlyDirectory(folder);
            var path = folder.FullName;
            File.WriteAllText(Path.Combine(path, input.Lean ? "Model.lean" : "model.rt"), source);
            if (input.Lean)
            {
                Directory.CreateDirectory(Path.Combine(path, "fixtures"));
                File.WriteAllText(Path.Combine(path, "fixtures", "payments.txt"), Input.Resource("payments.txt"));
                if (check == Check.Proof)
                {
                    // Inspect the compiled module from a separate file using a root-qualified name
                    // so unclosed namespaces or comments in Model.lean cannot hijack #print axioms.
                    string symbol = input.Identifier();
                    File.WriteAllText(Path.Combine(path, "Inspect.lean"),
                        $"import Model\n#print axioms _root_.{symbol}\n");
                }
            }
            string runArgs = input.Lean && check == Check.Proof
                ? $"{command} -R \"{path}\" \"{Path.Combine(path, "Model.lean")}\""
                : command;
            var result = isolation.Run(tools.Compiler(input.Lean), runArgs, path, scratch, token.Token);
            token.Token.ThrowIfCancellationRequested();
            if (!input.Lean || check == Check.Test) return result;

            var (hasWarnOrErr, formatted, _) = ParseLeanJson(result.Output);
            int code = result.Code != 0 || hasWarnOrErr ? (result.Code != 0 ? result.Code : 1) : 0;
            if (check == Check.Build || code != 0)
                return new Isolation.Result(code, formatted, result.PeakBytes);

            string target = input.Identifier();
            var inspect = isolation.Run(tools.Compiler(true),
                "-j1 -DwarningAsError=true -E hasSorry --json Inspect.lean",
                path, scratch, token.Token, leanPath: scratch);
            token.Token.ThrowIfCancellationRequested();
            long peak = Math.Max(result.PeakBytes, inspect.PeakBytes);
            var (inspectBad, inspectText, msgs) = ParseLeanJson(inspect.Output);
            string depPrefix = $"'{target}' depends on axioms:";
            string noAxioms = $"'{target}' does not depend on any axioms";
            // A genuine built-in #print axioms command on line 2 spans columns 0..6 ("#print")
            // and never contains trailing newlines or sorryAx.
            bool verifiedAxioms = inspect.Code == 0 && !inspectBad && msgs.Count == 1 &&
                msgs[0].Severity == "information" &&
                msgs[0].Line == 2 && msgs[0].Col == 0 && msgs[0].EndLine == 2 && msgs[0].EndCol == 6 &&
                !msgs[0].Data.Contains('\n') && !msgs[0].Data.Contains("sorryAx", StringComparison.Ordinal) &&
                (msgs[0].Data.StartsWith(depPrefix, StringComparison.Ordinal) || msgs[0].Data == noAxioms);
            if (!verifiedAxioms)
            {
                string message = string.IsNullOrWhiteSpace(inspectText)
                    ? "Proof axiom inspection failed or was shadowed."
                    : inspectText + "\nProof axiom inspection failed or was shadowed.";
                return new Isolation.Result(inspect.Code != 0 ? inspect.Code : 1, message, peak);
            }
            return new Isolation.Result(0, inspectText, peak);
        }
        finally { folder.Delete(true); }
    }
}
