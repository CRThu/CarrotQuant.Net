using System;
using System.Collections.Generic;

namespace CarrotBacktesting.NET.Abstraction.Data
{
    /// <summary>
    /// 数据区物理存储调度与元数据统一契约。
    /// 单点权威负责表元数据缓存管理与物理文件路径寻址、分区剪枝。
    /// </summary>
    public interface IStorageResolver
    {
        /// <summary>
        /// 按优先级排序的所有数据挂载点物理路径列表。
        /// </summary>
        IReadOnlyList<string> Mounts { get; }

        /// <summary>
        /// 检查数据区内是否存在指定表 ID 的数据目录或元数据。
        /// </summary>
        /// <param name="tableId">数据表唯一标识</param>
        bool HasTable(string tableId);

        /// <summary>
        /// 获取指定表的权威元数据聚合模型（单点权威缓存）。
        /// </summary>
        /// <param name="tableId">数据表唯一标识</param>
        /// <returns>不可变 TableMetadata 实体</returns>
        TableMetadata GetMetadata(string tableId);

        /// <summary>
        /// 基于表 ID 解析物理数据文件列表，支持按代码路由与起止日期时间分区剪枝。
        /// </summary>
        IReadOnlyList<string> ResolvePhysicalFiles(string tableId, string? symbol = null, MarketTime? startDate = null, MarketTime? endDate = null);

        /// <summary>
        /// 直通重载：直接基于已获取的表元数据解析物理文件列表，避免反复查询元数据缓存字典。
        /// </summary>
        IReadOnlyList<string> ResolvePhysicalFiles(TableMetadata metadata, string? symbol = null, MarketTime? startDate = null, MarketTime? endDate = null);
    }
}
