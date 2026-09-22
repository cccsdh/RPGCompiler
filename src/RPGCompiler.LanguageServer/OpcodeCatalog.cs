using System;
using System.Collections.Generic;
using System.Linq;

namespace RPGCompiler.LanguageServer
{
    public record OpcodeInfo(string Keyword, string Syntax, string Description, string Category);

    // The statement keywords/opcodes the parser recognizes, with the operand syntax this compiler
    // accepts (see Parser.cs / Generator.cs), used for completions and hovers
    public static class OpcodeCatalog
    {
        static readonly Dictionary<string, string> CondCodes = new()
        {
            ["EQ"] = "equal to", ["NE"] = "not equal to", ["LT"] = "less than",
            ["LE"] = "less than or equal to", ["GT"] = "greater than", ["GE"] = "greater than or equal to"
        };

        public static readonly IReadOnlyList<OpcodeInfo> All = Build();

        static readonly Dictionary<string, OpcodeInfo> ByKeyword =
            All.GroupBy(o => o.Keyword, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Looks up the opcode a line's first token names, e.g. "DCL-NAME" -> DCL-, "IFEQ" -> IFEQ, "Z-ADD" -> Z-ADD
        public static OpcodeInfo? Find(string token)
        {
            if (ByKeyword.TryGetValue(token, out var exact)) return exact;
            // free-form keywords are written "KEYWORD-" and may run straight into their operand
            // (or, for keywords like READ-/CALL-/BEGSR-, take an optional dash)
            var dash = token.IndexOf('-');
            if (dash > 0 && ByKeyword.TryGetValue(token.Substring(0, dash + 1), out var freeForm)) return freeForm;
            if (dash > 0 && ByKeyword.TryGetValue(token.Substring(0, dash), out var dashed)) return dashed;
            return null;
        }

        static List<OpcodeInfo> Build()
        {
            var list = new List<OpcodeInfo>
            {
                // free-form DSL
                new("DCL-", "DCL- name TYPE[(len)] [DIM(n)]", "Declare a variable, e.g. `DCL- EMPID INT`, `DCL- NAME CHAR(30)`, `DCL- TOTALS DEC(7,2) DIM(12)` (a native 0-based C# array).", "Declaration"),
                new("DCLF-", "DCLF- file [KEY(keyField)]", "Declare an in-memory, optionally keyed file used by CHAIN/READ/READE/READP/SETLL/DELET/WRITE/EXCPT/CLOSE. Seed it at runtime with `FileHelpers.Seed(name, records)`.", "Declaration"),
                new("DEFN", "DEFN sourceField newField", "Declare `newField` with the same type as the already-declared `sourceField`.", "Declaration"),
                new("EVAL-", "EVAL- expression", "Evaluate a raw C# expression/statement, e.g. `EVAL- TOTAL = TOTAL + 1`. `*INxx` indicator references are translated.", "Expression"),
                new("IF-", "IF- condition", "Start a conditional block (C# condition syntax), closed by ENDIF or END.", "Structured"),
                new("ELSEIF-", "ELSEIF- condition", "Additional branch of an IF- / IFxx block.", "Structured"),
                new("ELSE", "ELSE", "Else branch of an IF- / IFxx block.", "Structured"),
                new("ENDIF", "ENDIF", "Close an IF- / IFxx block.", "Structured"),
                new("DO-", "DO- count | DO- WHILE condition", "Loop `count` times, or while `condition` holds. Closed by ENDDO or END.", "Structured loop"),
                new("ENDDO", "ENDDO", "Close a DO- / DOUxx / DOWxx loop.", "Structured loop"),
                new("END", "END", "Close the innermost IF/DO block, a CASxx group, or a CASE group.", "Structured"),
                new("CALL", "CALL name", "Call a BEGSR subroutine (awaited) or an external method.", "Subroutine"),
                new("READ", "READ file [IND(eof)] | READ- file", "Read the next record from a DCLF- file; the indicator is set on end of file. Follow with READMAP- lines to map fields.", "I/O"),
                new("READMAP-", "READMAP- field -> variable", "Map a field of the record read by the preceding READ into a variable.", "I/O"),
                new("WRITE", "WRITE file field1=expr1,field2=expr2", "Append a record built from the field=expr pairs to a DCLF- file.", "I/O"),
                new("DBQ-", "DBQ- SELECT ... WHERE col = :param", "Run a SQL query; `:name` placeholders bind to variables of the same name. Follow with DBMAP- lines.", "Database"),
                new("DBMAP-", "DBMAP- column -> variable", "Map a column of the preceding DBQ- result into a variable.", "Database"),
                new("DBX-", "DBX- INSERT/UPDATE/DELETE ... :param", "Execute a SQL statement; `:name` placeholders bind to variables of the same name.", "Database"),
                new("EXEC SQL", "EXEC SQL statement", "Execute a SQL statement (alternate spelling of DBX-).", "Database"),
                new("APICALL-", "APICALL- METHOD url [jsonBody]", "Make an HTTP call (URL relative to RPGCOMPILER_API_BASE if not absolute). Follow with APIMAP- lines.", "API"),
                new("APIHDR-", "APIHDR- name:value", "Add an HTTP header to the next APICALL-.", "API"),
                new("APIBEARER-", "APIBEARER- token", "Add an `Authorization: Bearer` header to the next APICALL-.", "API"),
                new("APIMAP-", "APIMAP- json.path -> variable", "Map a value from the preceding APICALL- JSON response into a variable.", "API"),

                // classical opcodes
                new("ADD", "ADD target source | ADD a b result", "Add: `target += source`, or `result = a + b`.", "Arithmetic"),
                new("SUB", "SUB target source | SUB a b result", "Subtract: `target -= source`, or `result = a - b`.", "Arithmetic"),
                new("MULT", "MULT target source | MULT a b result", "Multiply: `target *= source`, or `result = a * b`. (`MUL` is accepted as an alias.)", "Arithmetic"),
                new("DIV", "DIV target source | DIV a b result", "Divide: `target /= source`, or `result = a / b`. An immediately following MVR gets the remainder.", "Arithmetic"),
                new("MVR", "MVR result", "Move the remainder of the immediately preceding DIV into `result`.", "Arithmetic"),
                new("SQRT", "SQRT source result", "Square root of `source` into `result`.", "Arithmetic"),
                new("XFOOT", "XFOOT array result", "Sum all elements of a DIM(n) array into `result`.", "Arithmetic"),
                new("Z-ADD", "Z-ADD source result", "Zero `result`, then add `source` (an assignment).", "Arithmetic"),
                new("Z-SUB", "Z-SUB source result", "Zero `result`, then subtract `source` (a negation).", "Arithmetic"),
                new("COMP", "COMP a b IND(hi,lo,eq)", "Compare `a` to `b`, setting the high/low/equal indicators (`-` = not specified).", "Comparison"),
                new("TESTN", "TESTN field IND(numeric,leadingBlanks,blank)", "Test whether a field is all-numeric, numeric with leading blanks, or all blank.", "Comparison"),
                new("TESTZ", "TESTZ field IND(plus,minus,zero)", "Test the sign of a numeric field (simplified: no byte-level zone model).", "Comparison"),
                new("MOVE", "MOVE source result", "Move `source` into `result` with type conversion (justification/padding not modeled).", "Move"),
                new("MOVEL", "MOVEL source result", "Move `source` into `result` with type conversion (justification/padding not modeled).", "Move"),
                new("MOVEA", "MOVEA source dest [destStartIndex]", "Copy array elements from `source` into `dest`, starting at `destStartIndex` (default 0).", "Move"),
                new("SETON", "SETON ind1 [ind2 ...]", "Turn indicators on. Read them with `*INxx` / `*IN(xx)` in expressions.", "Indicator"),
                new("SETOF", "SETOF ind1 [ind2 ...]", "Turn indicators off. (`SETOFF` is accepted as an alias.)", "Indicator"),
                new("TAG", "TAG label", "Mark a GOTO target.", "Branching"),
                new("GOTO", "GOTO label", "Branch to a TAG label (can't jump into a nested block).", "Branching"),
                new("CAS", "CAS subroutine", "Inside a CASxx group: the unconditional (else) branch. Standalone: call the subroutine (like EXSR).", "Structured"),
                new("CASE", "CASE selector", "Start a selector dispatch group of `value: sub`, `v1 OR v2: sub`, `v1 THRU v2: sub`, and `*ELSE: sub` lines, closed by END.", "Structured"),
                new("BEGSR", "BEGSR name", "Start a subroutine (closed by ENDSR). Call it with EXSR/CALL/CASxx.", "Subroutine"),
                new("ENDSR", "ENDSR", "End the current subroutine.", "Subroutine"),
                new("EXSR", "EXSR name", "Call a BEGSR subroutine.", "Subroutine"),
                new("EEXSR", "EEXSR name [resultVar]", "Call an external method, passing the following PARAM lines as positional arguments.", "Subroutine"),
                new("PARAM", "PARAM value", "A positional argument for the preceding EEXSR.", "Subroutine"),
                new("CHAIN", "CHAIN file key [IND(found)]", "Random-access read of a keyed DCLF- file.", "I/O"),
                new("READE", "READE file key [IND(noMatch)]", "Read the next record if its key matches; the indicator is set when it doesn't.", "I/O"),
                new("READP", "READP file [IND(bof)]", "Read the previous record.", "I/O"),
                new("SETLL", "SETLL file key", "Position a keyed file at the first record with key >= `key`.", "I/O"),
                new("DELET", "DELET file [IND(failed)]", "Delete the current record.", "I/O"),
                new("CLOSE", "CLOSE file", "Close a file.", "I/O"),
                new("DSPLY", "DSPLY message [result]", "Write `message` to the console; with `result`, also read a line of input into it.", "I/O"),
                new("EXCPT", "EXCPT file field1=expr1,field2=expr2", "Write an exception output record built from the field=expr pairs.", "I/O"),
                new("TIME", "TIME result", "Current time: a DateTime, or an HHmmss number/string depending on `result`'s type.", "Other"),
                new("DEBUG", "DEBUG \"label\" item", "Print a labelled diagnostic line.", "Other"),
                new("DUMP", "DUMP", "Print a program-state dump marker (simplified).", "Other"),
                new("LOKUP", "LOKUP value array [resultIndexVar] [IND(found)]", "Exact-match search of an array.", "Other"),
                new("SORTA", "SORTA array [DESC]", "Sort an array in place.", "Other"),
            };

            foreach (var (code, meaning) in CondCodes)
            {
                list.Add(new($"IF{code}", $"IF{code} a b", $"Start a conditional block, true when `a` is {meaning} `b`. Chain ANDxx/ORxx; close with END/ENDIF.", "Structured"));
                list.Add(new($"DOW{code}", $"DOW{code} a b", $"Do-while loop (tested before each pass) while `a` is {meaning} `b`. Close with END/ENDDO.", "Structured loop"));
                list.Add(new($"DOU{code}", $"DOU{code} a b", $"Do-until loop (tested after each pass) until `a` is {meaning} `b`. Close with END/ENDDO.", "Structured loop"));
                list.Add(new($"AND{code}", $"AND{code} a b", $"AND an extra `a` {meaning} `b` condition onto the preceding IFxx/DOUxx/DOWxx.", "Structured"));
                list.Add(new($"OR{code}", $"OR{code} a b", $"OR an extra `a` {meaning} `b` condition onto the preceding IFxx/DOUxx/DOWxx.", "Structured"));
                list.Add(new($"CAS{code}", $"CAS{code} a b subroutine", $"Call `subroutine` when `a` is {meaning} `b`; consecutive CASxx lines form an if/else-if group closed by END.", "Structured"));
            }
            return list;
        }
    }
}
