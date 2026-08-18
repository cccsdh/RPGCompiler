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
        RpgOp
    }

    public class RpgStatement
    {
        public RpgStatementType Type { get; set; }
        public string Raw { get; set; } = string.Empty;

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
