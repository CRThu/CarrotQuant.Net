using System;
using System.Collections.Generic;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// 数据子系统默认标的与双时间轴基础列名定义（单一事实来源 SSOT）。
    /// 收敛时序、事件与维表等数据流的默认列命名约定与兜底候选别名。
    /// </summary>
    public static class DefaultDataColumns
    {
        public const string Symbol = "symbol";
        public const string DateTime = "datetime";
        public const string Timestamp = "timestamp";
        public const string Date = "date";

        /// <summary>
        /// 默认时间列候选名称（按探测优先级排序：优先 timestamp，次选 datetime，兼容 date）。
        /// </summary>
        public static readonly string[] TimeCandidates = { Timestamp, DateTime, Date };

        /// <summary>
        /// 默认标的列候选名称（按探测优先级排序：优先 symbol，兼容 code）。
        /// </summary>
        public static readonly string[] SymbolCandidates = { Symbol, "code" };

        /// <summary>
        /// 事件实体映射保留键集合（由时间轴与标的代码统领，严禁作为实体普通业务属性映射）。
        /// </summary>
        public static readonly HashSet<string> ReservedEventKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            Symbol, DateTime, Timestamp, Date, "code"
        };

        /// <summary>
        /// 时序表默认非空核心列（未显式配置 required_fields 时生效）。
        /// </summary>
        public static readonly HashSet<string> DefaultRequiredTimeseriesFields = new(StringComparer.OrdinalIgnoreCase)
        {
            Symbol, DateTime, Timestamp, Date, "open", "high", "low", "close"
        };

        /// <summary>
        /// 事件表默认非空核心列（未显式配置 required_fields 时生效）。
        /// </summary>
        public static readonly HashSet<string> DefaultRequiredEventFields = new(StringComparer.OrdinalIgnoreCase)
        {
            Symbol, DateTime, Timestamp, Date
        };

        /// <summary>
        /// 维表默认非空核心列（默认为空，允许普通属性缺失）。
        /// </summary>
        public static readonly HashSet<string> DefaultRequiredFieldTableFields = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 统一判定指定列是否允许存在 NULL 值（单一事实来源）。
        /// 仅当列位于 requiredFields 中（或 requiredFields 包含通配符 "*"）时禁止 NULL。
        /// </summary>
        public static bool IsNullAllowed(string fieldName, IReadOnlySet<string>? requiredFields)
        {
            if (requiredFields == null || requiredFields.Count == 0) return true;
            return !(requiredFields.Contains("*") || requiredFields.Contains(fieldName));
        }

        /// <summary>
        /// 根据用户显式配置与表类别默认清单解析最终生效的非空列集合。
        /// 显式配置（含空集合）直接覆盖默认清单。
        /// </summary>
        public static IReadOnlySet<string> ResolveRequiredFields(IReadOnlySet<string>? configuredRequiredFields, IReadOnlySet<string> defaultRequiredFields)
        {
            return configuredRequiredFields ?? defaultRequiredFields;
        }

        /// <summary>
        /// 统一构造必填列缺失值异常（单一事实来源）。
        /// </summary>
        public static System.IO.InvalidDataException CreateRequiredNullException(
            string fieldName,
            int nullCount,
            int rowCount,
            IReadOnlyList<int> badIndices,
            string format = "Parquet")
        {
            string sampleStr = string.Join(", ", badIndices);
            string moreSuffix = nullCount > badIndices.Count ? " ..." : "";
            return new System.IO.InvalidDataException(
                $"{format} 列 '{fieldName}' 检测到缺失值 (NULL)：共 {nullCount}/{rowCount} 行无效 (占比 {(double)nullCount / rowCount:P2})。损坏样本行号: [{sampleStr}{moreSuffix}]。该字段位于非空必填清单 (required_fields) 中，严禁缺失。");
        }

        /// <summary>
        /// 统一构造 CSV 流式读取中的必填列缺失值异常。
        /// </summary>
        public static System.IO.InvalidDataException CreateRequiredCsvNullException(string filePath, string fieldName, int rowIndex)
        {
            return new System.IO.InvalidDataException(
                $"CSV 文件 '{filePath}' 第 {rowIndex} 行字段 '{fieldName}' 检测到缺失值 (NULL/空值)。该字段位于非空必填清单 (required_fields) 中，严禁缺失。");
        }
    }
}
