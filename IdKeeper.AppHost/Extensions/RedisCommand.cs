namespace IdKeeper.AppHost.Extensions;

internal static class RedisCommand
{
	/// <summary>
	/// AOF 없이 운영하던 볼륨(dump.rdb만 있음)을 처음 한 번 AOF 형식으로 옮기는 셸 명령.
	/// AOF를 켠 Redis는 AOF가 없으면 dump.rdb를 무시하고 빈 상태로 시작하므로, dump.rdb를 AOF의
	/// 기준 파일로 넣어 둔다. 임시 폴더에 만든 뒤 이름을 바꿔, 도중에 죽어도 반쯤 만든 AOF가 남지
	/// 않는다. 실패하면 Redis를 시작하지 않는다.
	/// </summary>
	public const string SeedAofFromRdb =
		"if [ -f dump.rdb ] && [ ! -e appendonlydir ]; then " +
		"rm -rf aof-seed && mkdir aof-seed && " +
		"cp dump.rdb aof-seed/appendonly.aof.1.base.rdb && " +
		"echo 'file appendonly.aof.1.base.rdb seq 1 type b' > aof-seed/appendonly.aof.manifest && " +
		"sync && mv aof-seed appendonlydir; fi";
}
