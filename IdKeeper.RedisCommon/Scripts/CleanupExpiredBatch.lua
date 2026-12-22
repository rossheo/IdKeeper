-- KEYS[1] = AllocatedId Bitmap
-- KEYS[2] = AllocatedId ExpiryIndex ZSET
-- ARGV[1] = entryKeyPrefix ("IdKeeper/AllocatedId/{AllocatedId}/")
-- ARGV[2] = byRequesterKeyPrefix ("IdKeeper/AllocatedId/{AllocatedId}/ByRequester/")
-- ARGV[3] = cutoffUnixSeconds (이 시각 이하로 만료된 것만 회수)
-- ARGV[4..] = 만료 처리 대상 id 목록(C#에서 ZRANGEBYSCORE로 청크 조회한 결과)
--
-- 목록 조회와 이 스크립트 사이에 갱신·재할당되거나 IgnoreExpire가 켜진 ID는 점수가 바뀌었거나
-- 사라졌으므로, 지우기 직전에 점수를 다시 확인해 살아 있는 리스를 회수하지 않는다.
-- 엔트리 해시가 없는 ID는 RemoveAtomic이 재사용 대기로 넘긴 것이라 비트와 점수만 정리된다.
--
-- 원본 CleanupExpiredJob과 동일하게 감사로그를 남기지 않는다.

local bitmapKey, expiryKey = KEYS[1], KEYS[2]
local entryPrefix = ARGV[1]
local byReqPrefix = ARGV[2]
local cutoff = tonumber(ARGV[3])
local removed = {}

for i = 4, #ARGV do
	local id = ARGV[i]
	local score = redis.call('ZSCORE', expiryKey, id)
	if score and tonumber(score) <= cutoff then
		local hkey = entryPrefix .. id
		local requester = redis.call('HGET', hkey, 'Requester')
		redis.call('SETBIT', bitmapKey, tonumber(id), 0)
		redis.call('DEL', hkey)
		redis.call('ZREM', expiryKey, id)
		if requester then
			redis.call('SREM', byReqPrefix .. requester, id)
		end
		table.insert(removed, id)
	end
end

return removed
