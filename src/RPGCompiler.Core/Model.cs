namespace RPGCompiler.Core
{
    // Share small domain types between parsers and generators.
    public enum RpgStatementType
    {
        Unknown,
        Dcl,
        Eval,
        If,
        ElseIf,
        Else,
        EndIf,
        Do,
        EndDo,
        BeginSr,
        EndSr,
        Call,
        Read,
        Write,
        ExecSql,
        DbQuery,
        DbExecute,
        ApiCall,
        ApiMap,
        ReadMap,
        DbMap,
        RpgOp,
        Tag,
        Goto,
        Comp,
        DclFile,
        Defn
    }

    public class RpgStatement
    {
        public RpgStatementType Type { get; set; }
        public string Raw { get; set; } = string.Empty;
        // 1-based line number of the source line this statement came from
        public int? Line { get; set; }

        // parsed helpers
        public string? VarName { get; set; }
        public string? VarType { get; set; }
        public int? VarLength { get; set; }

        public string? Expression { get; set; }
        public int? LoopCount { get; set; }
        public string? Condition { get; set; }
        public string? SubroutineName { get; set; }
        // database / api helpers
        public string? Sql { get; set; }
        public string? ApiMethod { get; set; }
        public string? ApiUrl { get; set; }
        public string? ApiBody { get; set; }
        // names of parameters referenced in Sql (e.g. :userId)
        public List<string>? ParamNames { get; set; }
        // Api headers and mappings
        public Dictionary<string, string>? ApiHeaders { get; set; }
        public List<ApiMapping>? ApiMappings { get; set; }
        // Generic holder for official RPG opcodes (e.g., READP, CHAIN, SETLL etc.)
        public string? RpgOp { get; set; }
        // Record mappings for READ operations
        public List<RecordMapping>? RecordMappings { get; set; }
        // Mappings for DB query results (column -> variable)
        public List<RecordMapping>? DbMappings { get; set; }
        // Factor 1 / Factor 2 operands for classical fixed-format opcodes (e.g. COMP)
        public string? Factor1 { get; set; }
        public string? Factor2 { get; set; }
        // Label name for TAG/GOTO
        public string? LabelName { get; set; }
        // Resulting indicator names for opcodes like COMP: [greaterThan, lessThan, equal] (null entry = not specified)
        public List<string?>? ResultingIndicators { get; set; }
        // Array dimension for DCL- declarations using DIM(n)
        public int? ArrayDim { get; set; }
    }

    // A problem the generator found while emitting code (e.g. an unrecognized statement)
    public class GeneratorDiagnostic
    {
        public int? Line { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public class ApiMapping
    {
        // JSON path (dot separated) and target variable name
        public string Path { get; set; } = string.Empty;
        public string TargetVar { get; set; } = string.Empty;
    }

    public class RecordMapping
    {
        public string Field { get; set; } = string.Empty; // field name in record
        public string TargetVar { get; set; } = string.Empty;
        public string? FileName { get; set; }
    }
}
