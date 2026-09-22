using System.Collections.Generic;

namespace RPGCompiler.Core.Classic
{
    public enum ClassicSeverity { Error, Warning, Information }

    // Line and columns are 1-based, as on the RPG coding forms (column 6 is the form type)
    public sealed record ClassicDiagnostic(int Line, int StartColumn, int EndColumn, ClassicSeverity Severity, string Message);

    // One conditioning indicator entry (columns 9-17): N (not) plus a 2-character indicator
    public sealed record IndicatorCondition(bool Not, string Indicator);

    public sealed class ExtensionSpec
    {
        public int Line { get; init; }
        public string FromFile { get; init; } = "";   // cols 11-18
        public string ToFile { get; init; } = "";     // cols 19-26
        public string Name { get; init; } = "";       // cols 27-32
        public int? PerRecord { get; init; }          // cols 33-35
        public int PerVector { get; init; }           // cols 36-39
        public int Length { get; init; }              // cols 40-42
        public char Packed { get; init; } = ' ';      // col 43
        public int? Decimals { get; init; }           // col 44 (blank = alphanumeric)
        public char Sequence { get; init; } = ' ';    // col 45
        // alternating vector (cols 46-57)
        public string AltName { get; init; } = "";    // cols 46-51
        public int AltLength { get; init; }           // cols 52-54
        public char AltPacked { get; init; } = ' ';   // col 55
        public int? AltDecimals { get; init; }        // col 56
        public char AltSequence { get; init; } = ' '; // col 57

        public bool IsCompileTime => PerRecord.HasValue && FromFile.Length == 0;
    }

    public sealed class CalcSpec
    {
        public int Line { get; init; }
        // cols 7-8 of the operation's line: blank, L0-L9, LR or SR (AN/OR continuation lines are
        // folded into Conditions)
        public string ControlLevel { get; init; } = "";
        // cols 9-17 of the line and any AN/OR lines before it, in disjunctive normal form: the
        // operation runs if every indicator of any one group matches (no groups = unconditioned)
        public List<List<IndicatorCondition>> Conditions { get; init; } = new();
        public string Factor1 { get; init; } = "";    // cols 18-27
        public string Op { get; init; } = "";         // cols 28-32
        public string Factor2 { get; init; } = "";    // cols 33-42
        public string Result { get; init; } = "";     // cols 43-48
        public string LengthText { get; init; } = ""; // cols 49-51, raw (DEFN uses +n / -n)
        public int? Length { get; init; }
        public int? Decimals { get; init; }           // col 52
        public bool HalfAdjust { get; init; }         // col 53
        public string?[] Resulting { get; init; } = new string?[3]; // cols 54-55, 56-57, 58-59

        public bool HasResulting => Resulting[0] != null || Resulting[1] != null || Resulting[2] != null;
    }

    public sealed class ClassicSource
    {
        public ControlOptions Options { get; set; } = new();
        public int? ControlLine { get; set; }
        public List<ExtensionSpec> Extensions { get; } = new();
        public List<CalcSpec> Calcs { get; } = new();
        // compile-time vector data, one record list per ** / VVECTOR group, in order
        public List<List<string>> CompileTimeData { get; } = new();
        public List<ClassicDiagnostic> Diagnostics { get; } = new();
    }
}
