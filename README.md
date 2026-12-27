# IdKeeper 개요

- IdKeeper는 snowflakeId에서 DataCenterId + WorkderId 혹은 NodeId라고 하는 Id를 발급하고 임대 기간을 주기적으로 업데이트하여 UniqueId를 할당하고 관리하는 RestAPI 서비스이다.

## 실행 방법 (Docker Compose)

`docker-compose.yaml`은 `IdKeeper.AppHost`(Aspire)에서 `aspire publish`로 생성한 정적
산출물이다. AppHost.cs를 바꾸면 아래 명령으로 재생성해야 한다.
Aspire CLI는 AppHost와 같은 17.x가 필요하다(`aspire update --self`로 업데이트).

```bash
aspire publish --apphost IdKeeper.AppHost/IdKeeper.AppHost.csproj -o aspire-output
cp aspire-output/docker-compose.yaml ./docker-compose.yaml
```

실행 전에 `.env.example`을 `.env`로 복사해 값을 채운다(이미지 태그, 포트, Redis
비밀번호, SnowflakeApiService용 X-API 키). `.env`는 `.gitignore`로 커밋되지 않는다.

```bash
cp .env.example .env
# .env 값을 채운 뒤
docker compose up -d
```

컨테이너가 비정상 종료되거나 서버가 재부팅되면 자동으로 다시 시작한다. 직접 멈춘 컨테이너는
다시 켜지 않는다.

Redis는 변경 사항을 AOF로 1초마다 디스크에 기록하므로, 갑자기 종료돼도 최근 1초 정도의 변경만
잃는다. AOF 없이 운영하던 `redis-data` 볼륨은 처음 시작할 때 `dump.rdb`에서 자동으로 옮긴다.
이전 버전의 `docker-compose.yaml`로 되돌렸다가 다시 올릴 때는 볼륨의 `appendonlydir`을 먼저
지워야 한다. 그대로 두면 되돌린 동안의 변경이 사라진다.

## 저장소 안내

이 GitHub 저장소가 공개(canonical) 소스이며, 커밋 히스토리는 공개 시점에 새로
시작했다. 배포는 여기 커밋된 `docker-compose.yaml` +
`.github/workflows/docker-publish.yml`(GHCR 이미지 빌드/푸시)을 기준으로 한다.

`main` 푸시와 `v*` 태그에서 `.github/workflows/ci.yml`이 빌드와 테스트를 먼저 실행하고, 통과한
경우에만 이미지와 NuGet 패키지를 게시한다.

## 서비스 구성

### C# Aspire 기반, Redis 단일 스택

데이터 저장소는 Redis 하나만 사용한다. 로컬 개발은 `IdKeeper.AppHost`(.NET Aspire)로
오케스트레이션하며, 배포용 Docker Compose 산출물은 `docker-compose.yaml`을 참고한다.

- 프로젝트
  - `IdKeeper.ApiService`
    - RestAPI
      - Id 할당 관련 API
        - Alloc (최초 할당)
        - Renew (임대 기간 갱신)
        - Remove (제거)
        - CountOfRemainId (남은 Id 개수 조회)
        - Version (버전 정보)
      - 설정 (IdKeeperSetting)
        - 임대 기간(Lease duration) 설정 (기본값: 48시간)
        - 최초 만료 시간(FirstTimeExpiration) 설정 (기본값: 10분, 1~20분 범위 설정 가능)
        - 회수 유예 시간(CleanupGracePeriod) 설정 (기본값: 10분, 0~1시간 범위 설정 가능. 0이면 유예 없음)
  - `IdKeeper.Client`
    - 노드 Id 임대 생명주기(Alloc/Renew/Remove, IdGen 슬롯 관리, 만료 시 발급 차단)를 담은 NuGet 라이브러리
    - 소비 앱이 자기 프로세스에 임베드해 네트워크 홉 없이 SnowflakeId를 발급한다 (`ISnowflakeIdGenerator.NextId()`)
    - GitHub Packages로 배포한다. 도입 방법과 주의사항은 `IdKeeper.Client/README.md` 참고
      - **GitHub Packages의 NuGet은 공개 패키지도 복원에 인증(PAT)이 필요**하다
  - `IdKeeper.SnowflakeApiService`
    - `IdKeeper.Client`를 소비하는 HTTP 게이트웨이. 라이브러리를 임베드할 수 없는 소비자용이다
      - Alloc (SnowflakeId 발급, 필요한 개수)
      - Version (버전 정보)
  - `IdKeeper.Web`
    - MudBlazor 기반 관리자 페이지
      - X-API Key / 화이트리스트 관리
        - CIDR과 DDNS 호스트명이 하나도 없으면 모든 IP를 허용한다. 하나라도 있으면 DNS 해석에 실패해도 제한을 유지한다
      - Id 목록 보기, 사용자/역할 관리, 감사 로그
        - 관리자가 계정을 잠그거나 역할을 바꾸면 그 사용자의 기존 로그인 세션도 끊긴다(보통 10초 이내, 최대 약 20초). 로그인 실패로 걸리는 자동 잠금은 기존 세션을 끊지 않는다
        - 잠기지 않은 관리자가 최소 1명은 남아야 하므로, 마지막 관리자는 잠금·역할 변경·계정 삭제가 거부된다
        - 비밀번호를 잊은 사용자는 관리자가 UserLockout 화면의 [비밀번호 초기화]로 임시 비밀번호를 발급한다(잠금은 풀지 않는다)
        - 로그인할 수 있는 관리자가 없으면 실행 중인 Web 컨테이너에서 비상용 명령을 쓴다. 임시 비밀번호를 출력하고 잠금도 푼다
          - Kubernetes: `kubectl exec -n idkeeper deploy/web-deployment -- dotnet IdKeeper.Web.dll reset-password <UserName>`
          - Docker Compose: `docker compose exec web dotnet IdKeeper.Web.dll reset-password <UserName>`
      - Redis 백업(예약/수동) 관리
        - 예약 백업이 30분 넘게 밀리면 매시 정각에 Discord로 알린다(성공할 때까지 반복)
        - 예약 백업은 클러스터 안에만 저장되므로, 내려받은 파일을 클러스터 밖에 따로 보관한다. 마지막으로 내려받은 백업이 3개월 넘게 지났거나 기록이 없으면 화면에 경고를 표시하고 매주 월요일 10시에 Discord로 알린다
  - `IdKeeper.RedisCommon`, `IdKeeper.Common`, `IdKeeper.ServiceDefaults`
    - 서비스 간 공유 Redis 접근/도메인 모델, OpenTelemetry 등 공통 설정
  - `IdKeeper.AppHost`
    - .NET Aspire 오케스트레이션(로컬 개발) + Docker Compose 산출물 생성
  - `IdKeeper.RedisBackupTool`
    - Redis 전체 키를 파일로 export/import하는 커맨드라인 도구(`export`/`import`)

## Id 할당에 대한 기본 정책 (SnowflakeId의 비트할당과 다르다)
| 비트 수    | 설명                                   |
| --------- | ------------------------------------------- |
| **1비트**  | 부호 비트, 항상 0 |
| **41비트** | 기준 시점(2026-01-01)부터의 밀리초 단위 타임스탬프 |
| **12비트** | DataCenterId + WorkerId 혹은 NodeId (4096개 지원 가능) |
| **10비트** | 같은 밀리초 내 생성된 Id를 구분하기 위한 시퀀스 번호. 초당 102만개 발급 가능 (1024 * 1000)|

- 다음과 같이 Process의 Id 소비량에 따라 각각 다르게 할당 받아서 사용한다.
  - Process마다 1~N개의 Id를 요청할 수 있다.
    - Process에서 1초에 소모되는 Id 갯수가 102만개를 넘는 경우 N개를 할당 받아서 Application 특성에 맞게 할당할 수 있다.
  - Process 내부에서는 N개를 할당 받아서 다음과 같은 방식으로 구현 가능하다.
    - RoundRobin 방식으로 순차적으로 할당
    - ThreadId를 % N으로 나누어서 할당
    - WorkerThread 개수만큼 할당 받고 Thread마다 1개씩 고정 할당(1:1 매칭)

## 임대 관련 용어
- 임대 기간: Lease duration (second 단위, 기본값: 48시간)

## 임대 기간 갱신 정책
- Application은 초기화 구간에 예외로 종료되는 경우가 있으므로 다음과 같이 단계별로 다르게 처리한다.
  - Step 1)
    - Application 최초 요청 (Alloc)
      - X-API 키
      - MachineId + PID + 프로세스 시작 시각 (각 OS 혹은 Docker container마다 MachineId를 가져올 수 있다. 시작 시각까지 포함해야 컨테이너에서 PID가 1로 고정되어도 재시작한 프로세스가 서로 구분된다.)
      - 필요한 Id 개수
    - 서버 처리
      - X-API 키가 일치하는지 확인한다.
      - 필요한 Id 개수만큼 할당 가능한지 확인한다.
      - 할당한 Id마다 Requester에 MachineId + PID + 프로세스 시작 시각을 등록한다.
      - 최초 임대 기간(Lease duration)은 10분으로 설정한다. (Renew시 임대 기간은 기본값으로 설정)
      - 같은 Requester가 이미 Id를 보유 중이면 멱등 처리한다. 요청 개수가 보유 개수와 같으면 기존 Id 목록을 그대로 반환하고 임대만 최초 만료 시간으로 갱신하며, 개수가 다르면 실패로 처리한다.
        - 응답이 유실되어(타임아웃 등) 클라이언트가 재시도한 경우를 복구하기 위함이다. Requester가 MachineId + PID + 프로세스 시작 시각이라 프로세스 단위로 유일하므로, 같은 Requester는 같은 프로세스임이 보장된다.
    - 서버 응답 (Success)
      - json array로 Id, ExpiredAtUtc를 받고, 임대 기간을 ExpiresInSeconds(초)로 받는다.
      - 요청을 보낸 시점부터 ExpiresInSeconds가 지나면 만료로 보고 프로그램을 종료한다.
    - 서버 응답 (Failure)
      - 서버 초기화 실패 및 프로그램 종료
  - Step 2)
    - Application 갱신 요청 (Renew)
      - X-API 키
      - 서버 초기화 과정 완료 후 MachineId + PID를 포함하여 Renew 요청을 보낸다.
    - 서버 처리
      - X-API 키가 일치하는지 확인한다.
      - Requester(MachineId + PID) 정보와 일치하는 Id 목록을 찾는다.
      - 임대 기간(Lease duration)을 기본값으로 ExpiredAtUtc를 업데이트 한다.
    - 서버 응답
      - json array로 Id, ExpiredAtUtc를 받고, 임대 기간을 ExpiresInSeconds(초)로 받는다.
      - 업데이트 요청 스케쥴러에 등록한다. (임대 기간 * 1/2 시점에 갱신하고, 갱신에 실패하면 만료 전까지 재시도한다)
      - 갱신 요청을 보낸 시점과 ExpiresInSeconds에 맞춰 만료 시점도 업데이트 한다.
  - Step 3)
    - Application 종료시 제거 요청 (Remove)
      - X-API 키
      - 서버 종료 과정에서 MachineId + PID를 포함하여 Remove 요청을 보낸다.
      - 요청 전에 신규 Id 발급을 먼저 차단하고, 진행 중인 발급이 모두 끝날 때까지 기다린다(드레인).
        - 노드 Id를 반납한 뒤에도 발급이 진행 중이면 서버가 재할당한 노드 Id와 겹칠 수 있으므로, 드레인 완료 후에만 반납한다.
      - 임대가 이미 무효화된 상태(만료 감지 등으로 발급이 중단된 경우)에는 반납할 노드 Id가 없으므로 요청을 보내지 않는다.
    - 서버 처리
      - X-API 키가 일치하는지 확인한다.
      - Requester(MachineId + PID) 정보와 일치하는 Id 목록을 제거한다. 제거된 노드 Id는 회수 유예 시간이 지난 뒤 다시 할당된다.
    - 서버 응답을 기다린 뒤 Application 종료
      - 종료 경로이므로 반납에 실패해도 fail-fast 하지 않고 오류를 로깅한 뒤 정상 종료한다. 반납되지 않은 노드 Id는 임대 만료 후 서버의 주기적 삭제로 회수된다.

## 임대 기간 만료시 삭제 정책
- RestAPI서버에서 10분마다 주기적으로 만료된 Id를 삭제한다.
- 단, 만료 즉시 삭제하지 않고 회수 유예 시간(CleanupGracePeriod, 기본값 10분)이 지난 것만 삭제한다.
  - 노드 Id가 실제로 다른 프로세스에게 넘어가는 시점은 이 삭제 작업이 실행될 때다. 새로 받은 프로세스는 기동 시점의 로컬 시각을 SnowflakeId의 타임스탬프로 쓰므로, 시계가 서버보다 뒤처져 있으면 이전 프로세스가 이미 쓴 시간대를 다시 지나 SnowflakeId가 중복된다. 만료를 로컬 시각으로 판단하는 구버전 클라이언트는 뒤처진 만큼 회수 뒤에도 발급을 계속하기도 한다. 유예를 두면 안전 조건이 "시계 오차 < 유예 시간"이라는 유한값이 되며, 시계 오차뿐 아니라 GC 스톨·컨테이너 프리즈·서버 레플리카 간 시계 차이도 함께 흡수한다.
  - 삭제 작업이 10분 주기이므로 **실효 회수 지연은 `유예 시간 + [0, 10분]`**이다. 유예 시간은 하한이지 정확값이 아니다.
  - 정상 종료(Remove)로 반납된 노드 Id에도 같은 유예를 적용한다(재사용 대기). 반납한 클라이언트의 시계가 앞서 있었다면 미래 타임스탬프로 이미 발급한 Id가 있어, 곧바로 재할당하면 다음 프로세스가 같은 Id를 만들 수 있기 때문이다.
    - 재사용 대기 중인 노드 Id는 관리 화면 목록에는 나타나지 않지만 잔여 Id 개수에는 사용 중으로 집계된다.
    - 빈 노드 Id가 모자라면 대기 중인 것을 오래된 순서로 당겨 할당한다. 대기 때문에 할당이 실패하지는 않지만, 이때는 유예가 보장되지 않는다.
  - 만료된 임대는 유예 기간 동안 해당 Id는 관리 화면에서 "만료됨"으로 표시되면서도 잔여 Id 개수에는 계속 사용 중으로 집계된다. 실제 할당 가능 여부와 일치하는 정상 동작이다.

## 백업 복원 정책
- 가져오기는 파일 전체를 먼저 검증하고(실제 Redis의 임시 키에 복원해 본다), 직전 상태를 자동 백업한 뒤 적용한다. 기존 키 삭제는 복원이 모두 끝난 뒤에 한다. 손상된 파일이나 버전이 맞지 않는 파일은 기존 데이터를 바꾸지 않고 거부된다.
- 파일에 `IdKeeper/`로 시작하지 않는 키가 있으면 쓰기 전에 멈추고 `IdKeeper/` 키만 가져올지, 모두 강제로 가져올지 묻는다(명령줄 도구는 `--foreign-keys skip|import`로 미리 지정 가능). 강제로 가져올 때 덮어쓰는 외부 키는 자동 백업에 포함되지 않는다. `IdKeeper/` 키가 하나도 없는 파일은 항상 거부된다.
- **노드 Id 할당 데이터는 대상 Redis에 할당이 하나라도 있으면 복원하지 않고 현재 상태를 유지한다.** 과거 할당 상태로 되돌리면 사용 중인 노드 Id가 다른 프로세스에 다시 할당되어 SnowflakeId가 중복된다.
- 할당이 전혀 없는 Redis(재해 복구, 새 환경)에는 파일의 할당 데이터도 복원한다.
  - 백업 이후에 할당되거나 갱신된 임대는 파일에 없거나 만료된 것으로 보이므로, **복원 후 실행 중인 클라이언트를 모두 재시작해야 한다.** 재시작 전까지는(최대 임대 기간의 절반) 노드 Id가 겹칠 수 있다.
- Renew는 노드 Id의 소유자가 요청한 Requester와 일치할 때만 성공한다. 하나라도 어긋나면 갱신하지 않고 빈 목록을 돌려주며, 클라이언트는 발급을 멈춘다.
- 마이그레이션은 대상이 현재 사용 중인 Redis와 같으면 거부한다.
- 전체 삭제 옵션 없이 마이그레이션하면 대상의 기존 키를 지우지 않고 병합한다. 단일 값은 덮어쓰고, 여러 항목으로 된 키는 같은 항목만 덮어쓰며 대상에만 있는 항목은 남긴다.
- 전체 삭제 옵션 없이 마이그레이션할 때 대상에 노드 Id 할당이 하나라도 있으면, 아무것도 바꾸지 않고 멈춘 뒤 할당 수와 겹치는 번호 수를 보여 주고 강제로 진행할지 묻는다. 이전에 이관했거나 이관이 도중에 실패한 대상도 마찬가지다.
  - 강제로 진행하면 대상에만 있는 할당은 유지하고, 겹치는 번호는 원본의 할당으로 바꾼다.
  - 겹치는 번호를 쓰던 대상 쪽 클라이언트는 다음 Renew에서 거부되어 발급을 멈추지만, 그전까지는 SnowflakeId가 중복될 수 있으므로 **먼저 종료해야 한다.**

## 운영 지표
OTLP 수집기를 설정하면(`OTEL_EXPORTER_OTLP_ENDPOINT`) HTTP·런타임 기본 지표와 함께 아래 지표를 보낸다. 지표만으로는 알림이 오지 않으므로 필요한 알림은 수집기에서 설정한다.

| 지표 | 서비스 | 설명 |
| --- | --- | --- |
| `idkeeper.client.ids.issued` | SnowflakeApiService | 발급한 SnowflakeId 수(누적) |
| `idkeeper.client.lease.remaining` | SnowflakeApiService | 노드 Id 임대가 만료되기까지 남은 시간(초). 0이면 발급이 중단된 상태 |
| `idkeeper.lease.requests` | ApiService | 할당·갱신 요청 수. `operation`(`alloc`, `renew`)과 `result`(`success`, `already_exists`, `insufficient_ids`, `clock_skew`, `not_found`)로 구분 |
| `idkeeper.node_ids.used` | ApiService | 할당된 노드 Id 수(1분마다 갱신). 모든 레플리카가 같은 값을 보내므로 합산하지 말고 최댓값을 쓴다 |
| `idkeeper.auth.rejections` | ApiService | API 키·IP 검사에서 거부한 요청 수. `reason`으로 구분 |

## 클라이언트 시계 오차(clock skew) 탐지
- 위 유예는 "시계 오차 < 유예 시간"일 때만 안전하다. 그 조건이 깨졌는지 서버가 직접 판정한다.
  - 클라이언트는 이 방향(자기 시계가 뒤처짐)을 스스로 검출할 수 없다. 서버의 현재 시각이 필요하기 때문이다.
- Alloc/Renew 요청에 `ClientUtcNow`(선택 필드)를 실어 보내면 서버가 `서버시각 - ClientUtcNow`를 계산한다. 양수면 클라이언트가 뒤처진 것이고, 이 방향이 주된 위험이다. 앞선 클라이언트는 거부하지 않지만, 미래 타임스탬프로 발급한 구간이 다음 프로세스와 겹치지 않는 것은 앞선 폭이 유예 시간보다 작고 위의 재사용 대기가 지켜질 때뿐이다.
  - **필드를 보내지 않으면 검사 자체를 건너뛴다.** 따라서 서버·클라이언트 배포 순서는 양방향 모두 안전하다.
- 임계값은 `CleanupGracePeriod` 하나에서 파생한다. 별도 설정을 두면 유예 기간과 조용히 어긋나 유예가 덮으려던 중복 창이 되살아난다.
  - 유예의 절반 초과: 경고 로그 (앞선 방향도 시계 고장 신호이므로 경고한다)
  - 유예 초과: **Alloc을 409로 거부한다.** 응답 본문에 오차·임계값·조치(NTP 동기화)가 담긴다.
  - `CleanupGracePeriod`가 0이면 강제도 비활성화되고 로그만 남는다.
- **Renew는 어떤 경우에도 거부하지 않고 경고만 한다.**
  - 이미 발급 중인 클라이언트는 기동한 뒤 로컬 시각을 다시 읽지 않고 타임스탬프를 만들며, 갱신이 성공하는 동안에는 만료 시각이 계속 밀려 회수 시점에 도달하지 않는다. 여기서 거부하면 지금 안전한 프로세스를 죽이게 되고, NTP 장애는 보통 클러스터 단위라 전면 장애로 번진다.
- Alloc이 거부되면 클라이언트는 기동하지 못하고 재시도한다(3초에서 시작해 두 배씩 늘리며 60초를 상한으로 하는 지수 백오프, ±20% 지터). 헬스체크가 계속 Unhealthy이므로 Id를 발급하지 않으며, NTP가 교정되면 최대 60초 안에 재시작 없이 자동으로 정상 기동한다. 거부 사유는 클라이언트 로그에 응답 본문 그대로 남는다.
- requester별 마지막 관측값은 Redis에 기록되고(임대 기간 + 유예 시간 후 자동 만료) 오차가 경고 기준(유예의 절반)을 넘으면 관리 화면 `Allocated Ids`의 Requester 옆에 경고 아이콘이 표시된다. 아이콘에 마우스를 올리면 오차와 측정 시점을 볼 수 있다.
  - 최초 Alloc이 거부된 클라이언트는 할당된 Id가 없어 이 화면에는 나타나지 않는다. 대신 아래 Discord 알림과 서버 경고 로그(requester·오차·임계값·remoteIp 포함)로 확인한다.
- 매시 정각에 오차가 임계값을 넘은 클라이언트가 있으면 Discord 웹훅을 설정한 모든 사용자에게 알린다(`ClockSkewAlertJob`).
  - 거부(유예 초과)와 경고(유예의 절반 초과)를 함께 알리며, 거부 건을 앞에 나열한다. 조건이 해소될 때까지 매시간 반복된다(`CapacityAlertJob`과 동일한 상태 기반 알림).
  - 등급은 서버가 판정해 저장한 값을 그대로 쓴다 — 임계값이 `IdKeeper.ApiService` 설정이라 Web에서는 알 수 없고, 재계산하면 임계값을 두 곳에서 맞춰야 한다.
  - 관측값은 requester 인덱스로 조회하므로 **노드 Id를 받지 못한(= 거부된) 클라이언트도 포함**된다. 만료된 항목은 조회 시점에 인덱스에서 함께 정리된다.

## SnowflakeId 발급 정책 (IdKeeper.SnowflakeApiService)
- 초기화 (Alloc 응답 검증)
  - BitCount는 각 항목이 양수이고 합이 63이어야 한다. 위반 시 애플리케이션을 종료한다. (fail-fast)
  - 할당받은 노드 Id가 NodeId 비트 수 범위(0 ~ 2^N-1)를 벗어나면 애플리케이션을 종료한다. (fail-fast)
  - 할당받은 임대가 로컬 시계 기준으로 이미 만료 상태이면 애플리케이션을 종료한다. (fail-fast)
    - 로컬 시계가 최초 만료 시간보다 더 앞서 있는 경우이다. 그대로 기동하면 미래 타임스탬프로 발급하게 되어 노드 Id를 다음에 받는 프로세스와 Id가 겹칠 수 있다. 뒤처진 방향은 서버가 `ClientUtcNow`로 판정해 거부한다.
- 발급 (Alloc API)
  - 반환되는 Id 목록은 오름차순 정렬을 보장한다.
  - 대량 요청은 여러 Generator에 청크로 분산 발급한다.
    - 일부 청크가 실패하면 요청 전체를 실패 처리하고, 이미 소비된 Id는 재사용하지 않고 gap으로 버린다.
  - 헬스체크(`/health`)는 노드 Id 할당 여부와 임대 유효성을 함께 확인한다.
    - 발급 차단 조건과 동일하게 판정하므로, 모든 발급이 503인데 헬스체크만 정상으로 보고되는 구간이 생기지 않는다.
- 임대 갱신/만료
  - 초기화 직후 첫 갱신을 즉시 1회 수행하여 갱신 경로가 정상인지 조기에 검증한다.
  - 갱신 응답을 아래와 같이 구분하여 처리한다.
    - 전송 실패(네트워크 오류·타임아웃·5xx)이거나 응답 형식이 비정상인 경우: 임대 소멸의 근거가 아니므로 재시도한다.
    - 서버가 200 + 빈 Id 목록으로 응답한 경우: 임대가 서버에 존재하지 않는다는 확정 신호이므로 즉시 Id 발급을 차단하고 애플리케이션을 종료한다. (fail-fast)
    - 갱신된 Id 개수가 보유한 Generator 개수와 다른 경우: 일부 노드 Id가 서버에서 사라진 것이며 어느 쪽이 유효한지 특정할 수 없으므로 즉시 Id 발급을 차단하고 애플리케이션을 종료한다. (fail-fast)
  - 갱신 재시도 간격은 RenewLoopDuration(기본값: 10분)을 상한으로 하되, 갱신이 밀린 상태에서는 만료까지 남은 시간의 1/4로 좁혀 만료 전 최소 4회의 재시도를 확보한다. (하한 5초)
  - 만료는 요청을 보낸 시점부터 흐른 시간으로 판단하므로 서버와 로컬의 시계가 어긋나 있어도 영향을 받지 않는다.
    - 단조 시계와 로컬 시각 중 더 많이 흐른 쪽을 쓴다. 로컬 시각이 뒤로 조정돼도 만료가 늦어지지 않고, 단조 시계가 멈추는 호스트 절전·일시정지 뒤에도 만료를 놓치지 않는다.
    - 실행 중에 로컬 시각이 남은 임대 기간보다 크게 앞으로 뛰면 실제보다 일찍 만료되어 종료된다. Id 중복보다 안전한 쪽을 택한 것이다.
    - 서버가 `ExpiresInSeconds`를 보내지 않는 구버전이면 `ExpiredAtUtc`와 로컬 시각의 차이로 임대 기간을 계산하므로 시계 오차의 영향을 받는다. 서버를 먼저 배포하는 것이 좋다.
  - 임대가 만료되면 만료 감지를 기다리지 않고 즉시 Id 발급을 차단(503)하고 애플리케이션을 종료한다.
    - 만료된 노드 Id는 서버가 다른 프로세스에 재할당할 수 있으므로 Id 중복을 방지하기 위함이다.

## X-API 관련 정책
- MudBlazor로 관리 페이지에서 관리한다.
- X-API 마다 Description과 만료일을 지정할 수 있다.