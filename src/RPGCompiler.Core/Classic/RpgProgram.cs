using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RPGCompiler.Core.Classic
{
    // Control Specification (H) options that affect run-time behavior
    public sealed record ControlOptions
    {
        public char Debug { get; init; } = ' ';          // col 15: '1' compiles DEBUG operations
        public char InvertedPrint { get; init; } = ' ';  // col 21: ' ' domestic, I/J international, D United Kingdom
        public char DateFormat { get; init; } = ' ';     // col 23: M/D/Y order of UDATE
        public char Collating { get; init; } = ' ';      // col 26: ' '/E EBCDIC, S ASCII
        public char RunTimeError { get; init; } = ' ';   // col 49: ' '/S end the program, G continue
        public char HaltIndicator { get; init; } = ' ';  // col 50: ' '/S end in an orderly manner, G continue
        public char Dialect { get; init; } = ' ';        // col 51: ' ' RPG II, '1' RPG I
    }

    public enum CalcPhase { Detail, Total }

    // Base class of programs generated from fixed-format RPG source. Generated code declares the
    // program's fields and implements Calcs; this class runs the RPG program logic cycle (Section
    // 3) and provides the operation codes' run-time semantics.
    public abstract partial class RpgProgram
    {
        protected RpgProgram(ControlOptions options)
        {
            Options = options;
            Ind = new Indicators();
            IN = new RpgVector(Ind);
            var now = Clock();
            BeginningOfJob = now;
            var yy = now.Year % 100;
            UMONTH = ReadOnlyNum("UMONTH", 2, now.Month);
            UDAY = ReadOnlyNum("UDAY", 2, now.Day);
            UYEAR = ReadOnlyNum("UYEAR", 2, yy);
            var dateOrder = options.DateFormat != ' ' ? options.DateFormat
                : options.InvertedPrint is 'D' or 'I' or 'J' ? 'D' : 'M';
            UDATE = ReadOnlyNum("UDATE", 6, dateOrder switch
            {
                'D' => now.Day * 10000 + now.Month * 100 + yy,
                'Y' => yy * 10000 + now.Month * 100 + now.Day,
                _ => now.Month * 10000 + now.Day * 100 + yy
            });
            JDATE = ReadOnlyNum("JDATE", 5, yy * 1000 + now.DayOfYear);
            UTIME = ReadOnlyNum("UTIME", 6, now.Hour * 10000 + now.Minute * 100 + now.Second);
            UDAYNM = new CharField("UDAYNM", 9) { ReadOnly = true };
            UDAYNM.SetZoned(now.DayOfWeek.ToString().ToUpperInvariant());
        }

        static NumField ReadOnlyNum(string name, int length, int value)
        {
            var f = new NumField(name, length, 0) { ReadOnly = true };
            f.Assign(RpgDecimal.FromInt(value));
            return f;
        }

        // overridable for tests; RPG captures the date and time once, at beginning of job
        public static Func<DateTime> Clock { get; set; } = () => DateTime.Now;
        // optional safety limit on program cycles (0 = unlimited): with no primary file the cycle
        // repeats until LR is turned on, exactly as in RPG, so a program that never sets LR loops
        public static int MaxCycles { get; set; }

        public TextReader In { get; set; } = Console.In;
        public TextWriter Out { get; set; } = Console.Out;

        public ControlOptions Options { get; }
        public Indicators Ind { get; }
        public DateTime BeginningOfJob { get; }

        // special words
        public RpgVector IN { get; }
        public NumField UDATE { get; }
        public NumField JDATE { get; }
        public NumField UMONTH { get; }
        public NumField UDAY { get; }
        public NumField UYEAR { get; }
        public NumField UTIME { get; }
        public CharField UDAYNM { get; }

        // generated: the calculation specifications (detail or total), as one method so GOTO can
        // branch between detail calculations, total calculations and subroutines
        protected abstract void Calcs(CalcPhase phase);

        // generated: compile-time vector loading and other BOJ initialization
        protected virtual void Initialize() { }

        // generated: every field and vector, for DUMP
        protected virtual IEnumerable<(string Name, object Data)> DumpItems() => Array.Empty<(string, object)>();

        static readonly string[] ControlLevels = Enumerable.Range(1, 9).Select(i => "L" + i).ToArray();
        static readonly string[] HaltIndicators = Enumerable.Range(0, 10).Select(i => "H" + i).ToArray();

        // Runs the program logic cycle to end of job
        public void Run()
        {
            Initialize();
            var firstCycle = true;
            var cycles = 0;
            while (true)
            {
                // step 2: heading and detail output (Output Specifications are not supported yet)
                if (firstCycle) Ind["1P"] = true;

                // step 3: indicator initialization
                var halted = HaltIndicators.Where(h => Ind[h]).ToList();
                if (halted.Count > 0)
                {
                    Out.WriteLine($"HALT INDICATOR {string.Join(", ", halted)} ON");
                    if (Options.HaltIndicator != 'G')
                    {
                        OrderlyEnd();
                        return;
                    }
                }
                Ind.SetAll(ControlLevels, false);
                Ind.SetAll(HaltIndicators, false);
                Ind["1P"] = false;
                if (Options.Dialect == '1') Ind["LR"] = false;
                Ind["L0"] = true;

                // step 4: last record test
                if (Ind["LR"] && Options.Dialect != '1')
                {
                    OrderlyEnd();
                    return;
                }

                // steps 5-7: no primary/secondary files yet, so there is no record to select
                if (firstCycle)
                {
                    firstCycle = false;
                }
                else
                {
                    // steps 9-10: total calculations and total output
                    Calcs(CalcPhase.Total);
                }

                // steps 11-12: end of job
                if (Ind["LR"])
                {
                    EndOfJob();
                    return;
                }

                // step 16: detail calculations
                Calcs(CalcPhase.Detail);

                if (MaxCycles > 0 && ++cycles >= MaxCycles)
                    throw new RpgRuntimeException($"Program did not turn on LR within {MaxCycles} cycles");
            }
        }

        // step 8: turn on L0-L9 and LR, then final total calculations and end of job
        void OrderlyEnd()
        {
            Ind.SetAll(ControlLevels, true);
            Ind["L0"] = true;
            Ind["LR"] = true;
            Calcs(CalcPhase.Total);
            EndOfJob();
        }

        // step 12: files would be closed and vectors written here
        void EndOfJob() => Out.Flush();

        // A run-time error such as DIVIDE BY ZERO: with G in column 49 of the Control
        // Specification the program reports it and continues; otherwise it ends
        protected void RuntimeError(string message)
        {
            if (Options.RunTimeError == 'G')
            {
                Console.Error.WriteLine("RPG RUN-TIME ERROR: " + message);
                return;
            }
            throw new RpgRuntimeException(message);
        }

        // Resulting indicators (columns 54-59): each named indicator is turned off, then on if its
        // condition holds (an indicator named in two positions is on if either condition holds)
        protected void SetResulting(string? i1, bool c1, string? i2, bool c2, string? i3, bool c3)
        {
            if (i1 != null) Ind[i1] = false;
            if (i2 != null) Ind[i2] = false;
            if (i3 != null) Ind[i3] = false;
            if (i1 != null && c1) Ind[i1] = true;
            if (i2 != null && c2) Ind[i2] = true;
            if (i3 != null && c3) Ind[i3] = true;
        }

        // plus / minus / zero-or-blank resulting indicators for a result field
        protected void SetStatus(IRpgValue result, string? plus, string? minus, string? zero)
        {
            if (result.IsNumeric)
                SetResulting(plus, result.Number.Sign > 0, minus, result.Number.Sign < 0, zero, result.Number.IsZero);
            else
                SetResulting(plus, false, minus, false, zero, result.Zoned.Trim().Length == 0);
        }

        // high / low / equal resulting indicators from a comparison result
        protected void SetCompare(int comparison, string? high, string? low, string? equal) =>
            SetResulting(high, comparison > 0, low, comparison < 0, equal, comparison == 0);

        static string Display(IRpgValue v) => v.IsNumeric ? v.Number.ToString() : v.Zoned.TrimEnd();

        // DSPLY: shows Factor 1 (if any); with a Result Field, shows it and reads a replacement
        // value from the operator. An unindexed array is shown (and read) one element per line.
        protected void Dsply(object? factor1, object? result)
        {
            if (factor1 != null)
                foreach (var v in Items(factor1)) Out.WriteLine(Display(v));
            if (result == null) return;
            foreach (var v in Items(result))
            {
                Out.WriteLine(Display(v));
                Out.Flush();
                var input = In.ReadLine() ?? string.Empty;
                var target = (IRpgTarget)v;
                if (target.IsNumeric)
                    target.Assign(RpgDecimal.TryParse(input, out var n) ? n : RpgDecimal.Zero);
                else
                    target.SetZoned(CharField.Fit(input, target.Length));
            }
        }

        static IEnumerable<IRpgValue> Items(object item) => item switch
        {
            RpgVector v => v.Elements,
            IRpgValue value => new[] { value },
            _ => Array.Empty<IRpgValue>()
        };

        // DEBUG: a record identifying the operation and the indicators that are on, then the
        // Result Field's name and contents
        protected void Debug(IRpgValue? label, object? result, string? resultName)
        {
            var on = string.Join(" ", Ind.On);
            Out.WriteLine($"DEBUG {(label == null ? "" : Display(label) + " ")}INDICATORS ON {on}".TrimEnd());
            if (result is RpgVector vector)
                for (int i = 1; i <= vector.Count; i++) Out.WriteLine($"{vector.Name},{i} {vector.At(i).Zoned}");
            else if (result is IRpgValue value)
                Out.WriteLine($"{resultName} {value.Zoned}");
        }

        // DUMP: a symbolic dump of the indicators that are on and every field and vector
        protected void Dump()
        {
            Out.WriteLine($"SYMBOLIC DUMP OF {GetType().Name} AT {DateTime.Now.ToString("G", CultureInfo.InvariantCulture)}");
            Out.WriteLine("INDICATORS ON: " + string.Join(" ", Ind.On));
            foreach (var (name, data) in DumpItems().OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                if (data is RpgVector vector)
                {
                    var kind = vector.IsTable ? "TABLE" : "ARRAY";
                    Out.WriteLine($"{name,-6} {kind} ({vector.Count} x {Describe(vector.ElementLength, vector.IsNumeric, vector.ElementDecimals)})");
                    for (int i = 1; i <= vector.Count; i++) Out.WriteLine($"    {name},{i} = {Display(vector.At(i))}");
                    if (vector.IsTable) Out.WriteLine($"    HOLD AREA (POINTER {vector.HoldPointer}) = {Display(vector.Hold!)}");
                }
                else if (data is IRpgValue v)
                {
                    Out.WriteLine($"{name,-6} {Describe(v.Length, v.IsNumeric, v.Decimals)} = {Display(v)}");
                }
            }
        }

        static string Describe(int length, bool numeric, int decimals) =>
            numeric ? $"NUMERIC {length},{decimals}" : $"ALPHA {length}";

        // TIME: HHMMSS in a 6-digit field; HHMMSS plus the date (mmDDYY, or DDmmYY when column 21
        // of the Control Specification is D, I or J) in a 12-digit field
        protected void Time(IRpgTarget result)
        {
            var now = Clock();
            long time = now.Hour * 10000 + now.Minute * 100 + now.Second;
            if (result.Length >= 12)
            {
                var yy = now.Year % 100;
                long date = Options.InvertedPrint is 'D' or 'I' or 'J'
                    ? now.Day * 10000 + now.Month * 100 + yy
                    : now.Month * 10000 + now.Day * 100 + yy;
                result.Assign(RpgDecimal.FromInt(time * 1000000 + date).WithScale(result.Decimals));
            }
            else
            {
                result.Assign(RpgDecimal.FromInt(time).WithScale(result.Decimals));
            }
        }
    }
}
