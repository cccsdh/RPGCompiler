using System;
using System.Collections.Generic;
using System.Linq;

namespace RPGCompiler.LanguageServer
{
    // What an operation code does with each Calculation Specification field (Section 16 of the
    // ClearPath MCP RPG Programming Reference Manual), for hovers and completions in fixed-format
    // source. Null means the field must be blank.
    public record ClassicOpInfo(string Op, string Summary, string? Factor1, string? Factor2, string? Result,
        string? Resulting, bool Supported = true);

    public static class ClassicOpcodeCatalog
    {
        const string PlusMinusZero = "plus (54-55) / minus (56-57) / zero (58-59): set from the Result Field's value";
        const string HighLowEqual = "high (54-55) / low (56-57) / equal (58-59): Factor 1 compared with Factor 2";

        static readonly Dictionary<string, string> CondNames = new()
        {
            ["EQ"] = "equal to", ["NE"] = "not equal to", ["LT"] = "less than",
            ["LE"] = "less than or equal to", ["GT"] = "greater than", ["GE"] = "greater than or equal to"
        };

        public static readonly IReadOnlyList<ClassicOpInfo> All = Build();

        static readonly Dictionary<string, ClassicOpInfo> ByOp = All.ToDictionary(o => o.Op, StringComparer.OrdinalIgnoreCase);

        public static ClassicOpInfo? Find(string op) => ByOp.TryGetValue(op.Trim(), out var info) ? info : null;

        static List<ClassicOpInfo> Build()
        {
            var list = new List<ClassicOpInfo>
            {
                new("ADD", "Adds Factor 2 to Factor 1 and stores the sum in the Result Field, with decimal alignment and truncation (or rounding with H) to the Result Field's size.",
                    "numeric addend (blank = the Result Field)", "numeric addend", "numeric result", PlusMinusZero),
                new("SUB", "Subtracts Factor 2 from Factor 1 into the Result Field.", "minuend (blank = the Result Field)", "subtrahend", "numeric result", PlusMinusZero),
                new("MULT", "Multiplies Factor 1 by Factor 2 into the Result Field.", "multiplicand (blank = the Result Field)", "multiplier", "numeric result", PlusMinusZero),
                new("DIV", "Divides Factor 1 by Factor 2 into the Result Field. The remainder is kept only for an immediately following MVR. Dividing by zero is a DIVIDE BY ZERO run-time error.",
                    "dividend (blank = the Result Field)", "divisor", "numeric quotient", PlusMinusZero),
                new("MVR", "Moves the remainder of the immediately preceding DIV into the Result Field.", null, null, "numeric field for the remainder", PlusMinusZero),
                new("SQRT", "Square root of Factor 2 into the Result Field, rounded automatically. A negative value is a SQRT OPERATION ERROR.", null, "numeric value", "numeric result", PlusMinusZero),
                new("XFOOT", "Sums the elements of the numeric array in Factor 2 into the Result Field.", null, "numeric array", "numeric result (not a whole array)", PlusMinusZero),
                new("Z-ADD", "Zeroes the Result Field, then adds Factor 2.", null, "numeric value", "numeric result", PlusMinusZero),
                new("Z-SUB", "Zeroes the Result Field, then subtracts Factor 2 (changes its sign).", null, "numeric value", "numeric result", PlusMinusZero),
                new("COMP", "Compares Factor 1 with Factor 2 and sets the resulting indicators. Numeric values compare after decimal alignment; alphanumeric values are blank-padded and compared in the EBCDIC collating sequence.",
                    "value to compare", "value to compare (same type)", null, HighLowEqual),
                new("TESTN", "Tests an alphanumeric Result Field for numeric data.", null, null, "alphanumeric field to test",
                    "all numeric (54-55) / numeric with leading blanks (56-57) / all blank (58-59)"),
                new("TESTZ", "Tests the zone of the Result Field's leftmost character (a numeric field's sign).", null, null, "field to test",
                    "plus: A-I, &, +0 (54-55) / minus: J-R, -, -0 (56-57) / other (58-59)"),
                new("TESTB", "Tests bits of a 1-byte alphanumeric field.", null, "bit numbers ('0'-'7', bit 0 leftmost) or a 1-byte field", "1-byte alphanumeric field",
                    "all off (54-55) / some on (56-57) / all on (58-59)"),
                new("BITON", "Turns on the bits named in Factor 2 in a 1-byte alphanumeric field.", null, "bit numbers ('0'-'7') or a 1-byte field", "1-byte alphanumeric field", null),
                new("BITOF", "Turns off the bits named in Factor 2 in a 1-byte alphanumeric field.", null, "bit numbers ('0'-'7') or a 1-byte field", "1-byte alphanumeric field", null),
                new("MOVE", "Moves Factor 2 into the Result Field starting from the rightmost character. Between numeric and alphanumeric data the digit portions move and the sign travels in the zone of the rightmost character; decimal points are ignored.",
                    null, "value to move", "receiving field", PlusMinusZero + " (zero/blank for alphanumeric)"),
                new("MOVEL", "Moves Factor 2 into the Result Field starting from the leftmost character.", null, "value to move", "receiving field", PlusMinusZero + " (zero/blank for alphanumeric)"),
                new("MOVEA", "Moves contiguous data between arrays and fields across element boundaries, from the leftmost position (or the indexed element).",
                    null, "array (optionally indexed), field or literal", "array (optionally indexed) or field", null),
                new("MHHZO", "Moves the zone of Factor 2's leftmost character to the Result Field's leftmost character.", null, "alphanumeric field", "alphanumeric field", null),
                new("MHLZO", "Moves the zone of Factor 2's leftmost character to the Result Field's rightmost character (a numeric field's sign).", null, "alphanumeric field", "field", null),
                new("MLHZO", "Moves the zone of Factor 2's rightmost character (a numeric field's sign) to the Result Field's leftmost character.", null, "field", "alphanumeric field", null),
                new("MLLZO", "Moves the zone of Factor 2's rightmost character (sign) to the Result Field's rightmost character (sign).", null, "field", "field", null),
                new("SETON", "Turns on the indicators named in columns 54-59.", null, null, null, "indicators to turn on"),
                new("SETOF", "Turns off the indicators named in columns 54-59.", null, null, null, "indicators to turn off"),
                new("GOTO", "Branches to the TAG (or ENDSR) label in Factor 2 - forward or backward, within or out of a subroutine.", null, "label", null, null),
                new("TAG", "Names a GOTO target.", "label", null, null, null),
                new("IF", "", null, null, null, null),
                new("ELSE", "Starts the alternative operations of an IFxx.", null, null, null, null),
                new("END", "Ends an IFxx, DO, DOUxx, DOWxx, CASxx group or CASE. For DO loops, conditioning indicators on END decide whether the loop repeats; Factor 2 of a DO's END is the increment.",
                    null, "DO increment (default 1)", null, null),
                new("DO", "Repeats the operations up to the matching END while the index is not greater than the limit.",
                    "starting value (default 1)", "limit value (default 1)", "index field (blank = internal)", null),
                new("CAS", "In a CASxx group: calls the subroutine unconditionally when no CASxx before it was satisfied.", null, null, "subroutine name", null),
                new("CASE", "Selects the operations under the first CASE label (value :, value THRU value :, value OR value :, *ELSE :) that matches the selection variable.",
                    null, "selection variable", null, null),
                new(":", "Ends a CASE label; the operations that follow run when the selection variable matches.", "label value, or *ELSE", null, null, null),
                new("THRU", "In a CASE label: this value and the next form a range.", "low end of the range", null, null, null),
                new("OR", "In a CASE label: this value or the next one.", "alternative value", null, null, null),
                new("BEGSR", "Starts a subroutine (after all detail and total calculations).", "subroutine name", null, null, null),
                new("ENDSR", "Ends a subroutine and returns to the operation after the EXSR/CASxx that called it.", "optional label (a GOTO target)", null, null, null),
                new("EXSR", "Calls the subroutine named in Factor 2.", null, "subroutine name", null, null),
                new("EEXSR", "Calls an external (library) subroutine with the PARAM operations that follow.", null, "external subroutine name", "result of a function", PlusMinusZero, Supported: false),
                new("PARAM", "A parameter for the preceding EEXSR (Factor 2 by value, Result Field by reference).", null, "value parameter", "reference parameter", null, Supported: false),
                new("DSPLY", "Displays Factor 1; with a Result Field, displays it and reads a new value from the operator.", "data to display", "display file", "field to display and accept", null),
                new("DEBUG", "Writes the indicators that are on (and the Result Field's contents) - compiled only when column 15 of the Control Specification is 1.", "identifying label", "output file", "field or vector to list", null),
                new("DUMP", "Writes a symbolic dump of the indicators and every field and vector.", null, "output file (optional)", null, null),
                new("DEFN", "Defines the Result Field like the field in Factor 2 (same type and decimals; columns 49-51 +n/-n adjust the length).", "*LIKE", "model field", "new field", null),
                new("LOKUP", "Searches the vector in Factor 2 for the search word; with a table name in the Result Field, also selects the corresponding table entry.",
                    "search word", "vector to search (,index to start at)", "related table (two-vector LOKUP)", "high (54-55) / low (56-57) / equal (58-59): what to search for, and what was found"),
                new("SORTA", "Sorts the array in Factor 2 into the sequence declared in the Extension Specifications.", null, "array", null, null),
                new("TIME", "Stores the time (HHMMSS) - with the date, in a 12-digit field - in the Result Field.", null, null, "6- or 12-digit numeric field", null),
                new("CHAIN", "Reads a record randomly by key or relative record number.", "key", "file", null, "not found (54-55)", Supported: false),
                new("READ", "Reads the next record of a demand or full-procedural file.", null, "file", null, "end of file (58-59)", Supported: false),
                new("READE", "Reads the next record if its key equals Factor 1.", "key", "file", null, "no match (58-59)", Supported: false),
                new("READP", "Reads the previous record.", null, "file", null, "beginning of file (58-59)", Supported: false),
                new("SETLL", "Positions a file at the first record whose key is not less than Factor 1.", "key", "file", null, null, Supported: false),
                new("DELET", "Deletes the current record.", null, "file", null, null, Supported: false),
                new("CLOSE", "Closes a file.", null, "file", null, null, Supported: false),
                new("EXCPT", "Writes exception output (E lines of the Output Specifications).", null, "file or output group (optional)", null, null, Supported: false),
                new("FORCE", "Selects the file to read in the next program cycle.", null, "file", null, null, Supported: false),
            };
            list.RemoveAll(o => o.Op == "IF");

            foreach (var (code, meaning) in CondNames)
            {
                list.Add(new($"IF{code}", $"Performs the operations up to ELSE/END if Factor 1 is {meaning} Factor 2 (ANDxx/ORxx lines can follow).", "value to compare", "value to compare", null, null));
                list.Add(new($"DOU{code}", $"Repeats the operations up to END until Factor 1 is {meaning} Factor 2, testing after each pass.", "value to compare", "value to compare", null, null));
                list.Add(new($"DOW{code}", $"Repeats the operations up to END while Factor 1 is {meaning} Factor 2, testing before each pass.", "value to compare", "value to compare", null, null));
                list.Add(new($"AND{code}", $"ANDs 'Factor 1 {meaning} Factor 2' onto the IFxx/DOUxx/DOWxx condition above.", "value to compare", "value to compare", null, null));
                list.Add(new($"OR{code}", $"ORs 'Factor 1 {meaning} Factor 2' onto the IFxx/DOUxx/DOWxx condition above.", "value to compare", "value to compare", null, null));
                list.Add(new($"CAS{code}", $"Calls the Result Field subroutine if Factor 1 is {meaning} Factor 2; consecutive CASxx lines form a group closed by END.",
                    "value to compare", "value to compare", "subroutine name", HighLowEqual));
            }
            return list;
        }
    }
}
