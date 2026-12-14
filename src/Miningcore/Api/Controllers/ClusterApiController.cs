using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Mining;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;

namespace Miningcore.Api.Controllers;

[Route("api")]
[ApiController]
public class ClusterApiController : ApiControllerBase
{
    public ClusterApiController(
        ClusterConfig clusterConfig,
        IConnectionFactory cf,
        IStatsRepository statsRepo,
        IBlockRepository blocksRepo,
        IPaymentRepository paymentsRepo,
        IMasterClock clock,
        ConcurrentDictionary<string, BitcoinPool> pools) : base(clusterConfig, cf)
    {
        this.statsRepo = statsRepo;
        this.blocksRepo = blocksRepo;
        this.paymentsRepo = paymentsRepo;
        this.clock = clock;
        this.pools = pools;
        enabledPools = new HashSet<string>(clusterConfig.Pools.Where(x => x.Enabled).Select(x => x.Id));
    }

    private readonly IStatsRepository statsRepo;
    private readonly IBlockRepository blocksRepo;
    private readonly IPaymentRepository paymentsRepo;
    private readonly IMasterClock clock;
    private readonly ConcurrentDictionary<string, BitcoinPool> pools;
    private readonly HashSet<string> enabledPools;

    #region Actions

    [HttpGet("blocks")]
    public async Task<Responses.Block[]> PageBlocksPagedAsync(
        [FromQuery] int page, [FromQuery] int pageSize = 15, [FromQuery] BlockStatus[] state = null)
    {
        var ct = HttpContext.RequestAborted;
        var blockStates = state is { Length: > 0 } ?
            state :
            new[] { BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned };

        var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, blockStates, page, pageSize, ct)))
            .Select(ModelMapper.ToApiBlock)
            .Where(x => enabledPools.Contains(x.PoolId))
            .ToArray();

        // enrich blocks
        foreach(var block in blocks)
        {
            if(!string.IsNullOrEmpty(block.Hash))
                block.InfoLink = string.Format(BitcoinConstants.ExplorerBlockLink, block.Hash);
        }

        return blocks;
    }

    #endregion // Actions
}
