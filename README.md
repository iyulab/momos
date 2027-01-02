# Momos

프로젝트의 구조·이력·결정·의도를 근거 등급이 붙은 딥 매뉴얼로 복원해 이해 부채를 줄이고, 그 매뉴얼을 바탕으로 정적 분석이 잡지 못하는 실행 환경의 결함과 설계 불일치를 자율 에이전트가 직접 재현해 찾아내는 도구.

## 대상

CI/CD 파이프라인 안에서, 개별 프로젝트 개발자가 릴리스 전 셀프 QC로 사용한다. 매뉴얼은 개발자뿐 아니라 코드를 다 읽지 않고 프로젝트를 지휘하는 PM·오너도 읽는다.

## 무엇이 아닌가

- 코드를 자동으로 고치는 도구가 아니다 — 발견·보고까지만 한다.
- 공식 인증기관(GS인증, CC인증 등) 역할을 대행하지 않는다.
- 요구사항의 사업적 타당성을 판단하지 않는다.
- 자체 이슈 트래커가 아니다 — 후속 조치는 [docket](https://github.com/iyulab/docket) 또는 GitHub Issues로 넘어간다.

## 현재 상태

Walking Skeleton 구현 진행 중. `.NET` solution(`Momos.Host`/`Momos.Worker`)이 존재하며, 둘은 별도 프로세스로 배포된다 — Worker가 Host를 poll해 대기 중인 검사 신청서를 가져와 실행하고 결과서를 제출한다. Host의 프로젝트 등록·검사 신청/결과 조회 API가 구현되어 있다: `POST /projects`, `GET /projects/{id}`, `POST /projects/{id}/inspection-requests`, `GET /inspection-requests/{id}`, `GET /inspection-requests/{id}/report`(자세한 내용은 [통합 계약](docs/integration-contract.md) 참고). 신청서는 제출 후 실제로 Worker에 의해 실행된다 — 대상 리포를 체크아웃하고, 샌드박스 환경에서 명령을 실행하며, 실제로 재현한 결함이 있으면 근거(명령 출력)와 함께 보고하고, 없으면 정직하게 지적 0건으로 완료한다. 실제 대상 리포에 대한 엔드투엔드 실행(Host+Worker+LLM+실행 샌드박스)이 검증됐다 — 남은 것은 지적 품질을 평가할 비교 방법론을 다듬는 것이다.

프로젝트 설계 이해 모델도 첫 단계가 구현되어 있다: `POST /projects/{id}/analysis-requests`로 분석을 요청하면 Worker가 대상 리포의 .NET 프로젝트 파일에서 구조(프로젝트)와 프로젝트 참조 관계를, git 이력에서 구성 요소별 변경 이력(커밋 수·최근 변경·이름을 언급한 커밋)을 결정적으로 추출하고, 그 위에서 언어 모델 패스가 매뉴얼의 장 구성과 장별 진술·요소(흐름·불변식·패턴·결정·의도)를 제안한다 — 분석한 커밋에서 근거가 확인된 제안만 모델에 들어가고(`Synthesized`로 표시), 나머지는 기각 건수로 기록된다. 모델은 `GET /projects/{id}/model`로, 개발자용 딥 리포트(마크다운 문서 트리)는 `GET /projects/{id}/model/report`로, 두 버전의 차이는 `GET /projects/{id}/model/diff`로 조회하고, 각 진술은 `POST /projects/{id}/model/claims/{claimKey}/corrections`로 확인·반박·교정할 수 있다. 모델 진술과 교정은 검사 에이전트가 지식 조회로 읽는 맥락이 된다. 증분 분석은 아직 구현되지 않았다 — 자세한 내용은 [통합 계약](docs/integration-contract.md#프로젝트-모델) 참고.

검진(`POST /projects/{id}/checkups`)은 설계 분석과 정적 품질 검사를 한 커밋에 돌려 결과지 하나로 낸다. 정적 품질 검사는 .NET 빌드, 패키지의 알려진 취약점과 폐기, 리포 자신의 시험, .NET 분석기의 보안 규칙, 커밋된 비밀, 큰 파일을 언어 모델 없이 판정한다. 빌드는 리포의 코드를 샌드박스 안에서 돌린다. 비밀 스캐너는 샌드박스 안에서 GitHub 릴리스에서 내려받아 체크섬이 맞을 때만 실행하므로, 샌드박스가 그곳에 닿지 못하면 그 판정은 «미시행»으로 남는다.

## 설정

`Momos.Host`는 `ConnectionStrings:MomosDb`(PostgreSQL 연결 문자열)와 지식 저장소 연결, 그리고 아래의 인증 키로 뜬다. 연결 문자열은 `localhost`를 가리키는 Development 기본값이 `appsettings.Development.json`에 커밋돼 있어(아래 "로컬 데이터베이스" 참고) 로컬에 해당 컨테이너만 띄우면 키만 주입하면 동작한다. Production 환경에서는 이 기본값이 적용되지 않으므로 반드시 환경 변수/시크릿으로 채워야 한다.

`Momos.Worker`는 에이전트 루프가 쓸 LLM 프로바이더 설정이 **필수**다. 현재 지원 프로바이더는 GPUStack(OpenAI 호환 self-hosted 엔드포인트)이며, 아래 세 값을 채우지 않으면 부팅 시 `OptionsValidationException`으로 즉시 실패한다:

```json
{
  "Momos": {
    "Llm": {
      "GpuStack": {
        "Endpoint": "<GPUStack 엔드포인트 URL>",
        "ApiKey": "<GPUStack API 키>",
        "Model": "<모델 이름, 예: qwen4-35b-a3b>"
      }
    }
  }
}
```

`appsettings.Development.json`에 커밋하지 말고 `dotnet user-secrets` 또는 환경 변수(`Momos__Llm__GpuStack__Endpoint` 등)로 주입한다.

검사 한 건은 따로 이어지는 대화 여럿으로 돈다 — 준비(빌드·실행 방법을 확인하고 살펴볼 영역을 나눔) → 데이터베이스 준비(샌드박스 옆 서비스를 켜 둔 경우: 스키마가 든 깨끗한 데이터베이스를 만드는 명령과 그 위에서 도는 예시 시험을 남김. Worker가 두 명령을 직접 실행해 도는 것만 받는다) → 앱 띄우기(브라우저에서 열리는 화면이 있는 리포: 샌드박스 안에서 앱을 띄우는 명령과 로그인 방법을 남김) → 저장되는 데이터에서 늘 지켜져야 하는 것과 그것을 지키는 자리(스키마의 제약 · 코드의 검사) 목록 → 띄운 앱에 기본 기록 넣기(뒤의 확인이 시작할 수 있게 앞서 있어야 하는 기록을 넣는 스크립트를 남김. Worker가 앱을 새로 띄워 첫 화면에서 돌려 보고 앱이 저장한 것만 받으며, 그 뒤로 띄울 때마다 돌린다) → 영역마다 의심 목록 → 지키는 자리가 없는 규칙과 의심마다 확인(화면의 의심과 저장 규칙은 띄운 앱을 브라우저로 써서, 나머지는 작은 시험을 써서 실행하고, 재현되면 지적하고 아니면 버림). 한도는 `Momos:Worker:Inspection`에서 바꾼다: `MaxAreas`(기본 4), `MaxSuspicionsPerArea`(기본 5), `MaxSurveyTokens`(준비, 기본 600000), `MaxDatabaseTokens`(데이터베이스 준비와 그 예시 시험 각각, 기본 1000000), `MaxAppTokens`(앱 띄우기, 기본 2000000), `MaxRecordsTokens`(앱에 기록 넣기, 기본 2000000), `MaxStoredRulesTokens`(저장 규칙, 기본 1000000), `MaxAreaTokens`(영역 하나, 기본 400000. 화면을 브라우저로 보는 영역은 `MaxScreenAreaTokens`, 기본 800000), `MaxCheckTokens`(의심 하나, 기본 1000000), `MaxCheckCalls`(의심 하나가 모델을 부르는 수, 기본 80 — 다 쓰기 전에 결론을 적으라고 알린다), `MaxTotalTokens`(검사 하나, 기본 16000000), `ReadsBeforeNudge`(기본 8), `MaxDuration`(기본 `01:30:00`), `MinCheckDuration`(의심 하나가 적어도 쓸 수 있는 시간, 기본 `00:06:00` — 시간이 모자라면 모두를 짧게 끊는 대신 뒤에 놓인 의심을 해 보지 않는다), `UsualModelCall`(모델 호출 하나가 평균 이만큼이면 느리지 않은 것으로 본다, 기본 `00:00:05` — 더 걸리면 앞의 두 시간을 그 비율로 늘린다), `MaxSlowDuration`(그렇게 늘린 `MaxDuration`의 상한, 기본 `02:30:00`). 지적이 없다고 다 본 것은 아니므로, 결과서의 호출 기록에 의심마다 어떻게 끝났는지(`SuspicionConfirmed`·`SuspicionDropped`, 이미 낸 지적과 같으면 `SuspicionAlreadyReported`, 이 환경에서 실행할 수 없으면 `SuspicionNotRunnable`, 결론이 없으면 `SuspicionUnsettled`, 시간이나 토큰이 떨어져 해 보지 못했으면 `SuspicionNotTried`)와 예산이 떨어져 일찍 끝난 대화(`PassEndedEarly`)가 남고, 보지 못한 것이 있으면 결과서의 `incompleteReason`에 모아 적는다.

대화 하나의 한도는 `Momos:Worker:AgentLoopLimits`에서 바꾼다: `MaxIterationsPerRequest`(도구 호출 왕복 수, 기본 40 — 다 쓰고 끝나면 호출 기록에 `RoundLimit` 항목이, 같은 호출만 되풀이해 끝나면 `RepeatedCall` 항목이 남는다), `MaxSessionTokens`(토큰 합계, 기본 1000000 — 위처럼 패스마다 정한 한도가 있으면 그것을 따른다), `MaxCommandOutputChars`(에이전트가 명령 하나에서 돌려받는 출력 글자 수, 기본 8000 — 넘으면 가운데가 잘린다), `MaxContextTokens`(모델의 컨텍스트 창 토큰 수, 기본 32000 — 쓰는 모델의 창보다 크게 두면 긴 검사가 모델 호출에서 실패한다), `ProtectedToolTokens`(원문 그대로 두는 최근 도구 출력의 토큰 수, 기본 8000).

분석 요청도 이 LLM을 쓴다 — 결정적 추출 뒤에 언어 모델 패스(장 구성을 정하는 개관 1회 + 장마다 1회)가 돈다. 한도는 `Momos:Worker:Analysis`에서 바꾼다: `Synthesis`(기본 `true`, `false`면 결정적 모델만 제출 — LLM 비용 없음), `Model`(비우면 위 GPUStack 모델), `MaxChapters`(기본 8), `MaxCommandOutputChars`(에이전트가 명령 하나에서 돌려받는 출력 글자 수, 기본 8000 — 넘으면 가운데가 잘리고 좁혀 읽으라는 안내가 붙는다), `MaxContextTokens`(모델의 컨텍스트 창 토큰 수, 기본 32000 — 자체 호스팅 모델은 에이전트 라이브러리의 카탈로그에 없어 직접 알려 줘야 한다), `ProtectedToolTokens`(원문 그대로 두는 최근 도구 출력의 토큰 수, 기본 8000 — 컨텍스트 창의 4분의 1 안팎을 권한다. 그보다 오래된 도구 출력은 모델 호출마다 짧은 자리표시로 가려진다), `ReadsBeforeNudge`(제안 없이 연달아 읽기만 한 호출 수, 기본 6 — 여기에 닿으면 읽은 것부터 제안하라는 안내가 도구 출력에 붙는다. 예산으로 끊긴 패스는 제안된 것만 남기 때문이다), `MaxOverviewTokens`(개관 패스 하나의 토큰, 기본 1000000 — 총 한도에 포함된다), `MaxChapterTokens`(장 패스 하나의 토큰, 기본 1000000), `MaxTotalTokens`(분석 하나의 토큰, 기본 9000000 — 개관 + 장 수 × 장당 한도와 같아 패스별 한도가 총량에 먼저 막히지 않는다), `MaxDuration`(기본 `00:45:00` — clone·추출 2분 + 개관 3분 + 8장 × 5분). 시간은 남은 장들이 나눠 쓴다 — 장마다 남은 시간의 제 몫만 쓸 수 있어 앞 장이 뒤 장의 시간을 다 가져가지 못한다. 토큰이나 시간 예산이 떨어진 장은 이미 검증된 내용을 부분 장으로 남기고(분석 범위에 「partial」로 기록), 모델 호출이 실패한 장은 통째로 버린다. 개관도 같다 — 예산으로 끊겨도 이미 검증된 장 계획은 유지하고 장 패스를 진행하며(「partial」로 기록), 모델 호출이 실패하거나 장을 하나도 계획하지 못했으면 결정적 모델만 남는다. 장 계획이 `MaxChapters`에 차면 에이전트에게 더 제안하지 말고 개관을 마치라고 알린다. 패스마다 시작과 끝에 로그 한 줄씩(시간·토큰 몫, 걸린 시간, 쓴 토큰, 도구별 호출 수와 실패 수, 기각 수, 제안 재촉 횟수)을 남긴다. 장 패스가 제안했지만 장에 배치하지 않은 진술·요소는 그 장이 커밋될 때 제안 순서대로 장 끝에 배치된다(예산으로 끊긴 부분 장도 같다). 어느 쪽이든 분석은 완료되며, 부분이거나 잃은 장과 이유는 분석 범위에 남는다. 오래 걸리는 요청은 Worker가 5분마다(`Momos:Worker:Pull:HeartbeatInterval`) 처리 중임을 알려 계속 쥐고 있는다. Host의 `Momos:Host:InspectionClaim:ReclaimTimeout`(기본 20분) 동안 알림이 없으면 Host는 버려진 것으로 보고 다른 Worker에 넘기므로, 알림 간격을 늘리거나 끄면 그 값도 함께 늘린다. 두 프로세스는 서로의 설정을 읽지 못해 이 결합은 설정으로만 지켜진다. 기본값의 근거: 한도 없이도 끝날 만큼 준 분석 한 번에서 장 여덟 개가 17만~95만 토큰(중앙값 약 72만)·24~71초에 스스로 끝났다. 장당 50만에서는 대부분이 잘려 요약과 배치를 마치지 못했다. 실제 사용량은 한도가 아니라 장이 끝나는 자리에서 정해지며, 그 분석은 모두 550만 토큰을 썼다.

Host의 API도 인증이 **필수**다 — `GET /health`를 뺀 모든 호출이 키를 요구한다. Host에는 운영자 키 `Momos:Host:OperatorAuth:ApiKey`(프로젝트와 통합 클라이언트 등록)와, Worker마다 이름을 붙인 키 `Momos:Host:WorkerAuth:Keys:<이름>`을 채운다(이름은 영문자·숫자·`.`·`-`·`_`). Worker는 자기 키를 `Momos:Worker:Host:ApiKey`에 채운다. 요청에는 그것을 돌린 Worker의 이름이 남고, 한 대만 막으려면 그 이름의 키를 뺀다. 운영자는 `GET /workers`로 어느 Worker가 언제 마지막으로 다녀갔고 무엇을 돌리는 중인지 본다. 키가 비어 있거나 둘이 같으면 부팅 시 `OptionsValidationException`으로 실패한다. CI 같은 외부 시스템에는 운영자 키를 주지 말고, 필요한 프로젝트만 허용한 통합 클라이언트 토큰을 발급해 준다([통합 계약](docs/integration-contract.md#인증) 참고). 키는 GPUStack 설정과 마찬가지로 커밋하지 말고 환경 변수(`Momos__Host__OperatorAuth__ApiKey`, `Momos__Host__WorkerAuth__Keys__<이름>`, `Momos__Worker__Host__ApiKey`)로 주입한다.

Host는 결과지 언어의 기본값을 `Momos:Host:Reporting:DefaultLanguage`(기본 `en`, 지원 `en`·`ko`, 환경 변수 `Momos__Host__Reporting__DefaultLanguage`)로 정한다 — 검진 요청과 프로젝트에 언어가 없을 때 쓰이며, 지원하지 않는 값이면 기동 시 검증에서 실패한다.

Host는 프로젝트 지식 레이어(등록 문서·과거 지적사항·프로젝트 모델 진술을 색인해 Worker의 에이전트 루프가 검색하는 RAG)도 갖고 있다. `Momos:Host:Knowledge:ConnectionString`(PostgreSQL, pgvector 확장 필요)이 필수이며, Host는 기동할 때 이 저장소를 초기화한다 — DB에 닿지 않거나, pgvector가 없거나, 테이블이 다른 임베딩 크기로 만들어져 있으면 그 이유와 설정 이름을 담아 **기동이 실패한다**. 임베딩은 `Momos:Host:Knowledge:EmbeddingEndpoint`/`EmbeddingApiKey`/`EmbeddingModel`(기본 `qwen3-embedding-0.6b`)/`EmbeddingDimension`(기본 `1024`)을 GPUStack 값으로 채우면 실제 의미 기반 검색이 동작한다. 엔드포인트는 `/v1`까지 적는다(예: `https://llm.example.com/v1`) — Host는 여기에 `/embeddings`만 덧붙인다. `EmbeddingEndpoint`는 Development 밖에서 필수다 — 비워 두면 의미 없는 벡터를 반환하는 인메모리 임베더가 쓰이므로, Development에서는 경고만 남기고 그 밖의 환경에서는 기동이 실패한다. `EmbeddingApiKey`만 있고 엔드포인트가 없는 설정도 기동 시 거부된다.

Host의 DB 롤이 `CREATE EXTENSION`을 실행할 수 없는 관리형 PostgreSQL에서는 관리자가 pgvector를 먼저 설치해 둔다 — 이미 있으면 Host는 그 문장을 보내지 않고 테이블만 만든다(그 롤에 스키마의 `CREATE` 권한이 필요하다).

### 로컬 데이터베이스

`Momos.Host`는 PostgreSQL을 사용한다 — 로컬 개발 시 다음처럼 컨테이너 하나로 기동할 수 있다:

```bash
docker run -d --name momos-pg-dev -e POSTGRES_PASSWORD=devpw -e POSTGRES_DB=momos -p 5432:5432 postgres:16-alpine
```

지식 레이어(`Momos:Host:Knowledge:ConnectionString`)는 pgvector 확장이 필요해 별도 이미지가 필요하다:

```bash
docker run -d --name momos-pg-knowledge-dev -e POSTGRES_PASSWORD=devpw -e POSTGRES_DB=momos_knowledge -p 5433:5432 pgvector/pgvector:pg16
```

테스트 스위트는 `Testcontainers.PostgreSql`로 컨테이너를 직접 관리하므로 위 수동 기동은 앱을 직접 `dotnet run`으로 띄울 때만 필요하다(Docker 데몬은 테스트에도 필요).

컨테이너를 띄운 뒤에는 마이그레이션을 수동으로 적용해야 한다 — 마이그레이션은 앱 시작 시점에 실행되지 않으므로, 갓 띄운 PostgreSQL은 스키마가 없는 빈 데이터베이스다:

```bash
dotnet tool restore && dotnet ef database update --project src/Momos.Host
```

## Worker 설치

[Releases](https://github.com/iyulab/momos/releases)에 올라오는 self-contained 바이너리와 설치 스크립트를 쓴다 — .NET 런타임을 미리 설치할 필요가 없다.

### 설치 스크립트

**Linux (x86_64 · arm64 — arm64 배포본은 0.2.0부터):**
```bash
curl -fsSL https://raw.githubusercontent.com/iyulab/momos/main/scripts/install-worker.sh | bash
```

**Windows (PowerShell 7+):**
```powershell
iwr https://raw.githubusercontent.com/iyulab/momos/main/scripts/install-worker.ps1 | iex
```

설치 중 다음 다섯 값을 물어본다(대화형 셸이 아니면 아래 환경변수로 미리 채워둘 수 있다):

| 값 | 대화형 프롬프트 | 비대화형 환경변수 |
|---|---|---|
| Worker→Host BaseUrl | `Momos Host BaseUrl` | `MOMOS_WORKER_HOST_BASEURL` |
| Worker→Host API Key | `Momos Worker API Key` | `MOMOS_WORKER_HOST_APIKEY` |
| GPUStack Endpoint | `GPUStack Endpoint` | `MOMOS_LLM_GPUSTACK_ENDPOINT` |
| GPUStack API Key | `GPUStack API Key` | `MOMOS_LLM_GPUSTACK_APIKEY` |
| GPUStack Model | `GPUStack Model` | `MOMOS_LLM_GPUSTACK_MODEL` |

값은 설치 디렉터리의 `appsettings.Production.json`에 기록된다(소유자 전용 권한). 기본 설치 경로는 Linux `~/.local/share/momos-worker`, Windows `%LOCALAPPDATA%\MomosWorker`이며 `MOMOS_WORKER_INSTALL_DIR` 환경변수로 바꿀 수 있다. 특정 버전을 설치하려면 `MOMOS_WORKER_VERSION=0.1.0`처럼 지정한다(기본은 최신 릴리스).

바이너리는 설치 경로의 `installs/<버전>/` 아래에 풀리고, `current`가 그 디렉터리를 가리킨다(Linux는 심볼릭 링크, Windows는 junction). 실행 파일은 `<설치경로>/current/Momos.Worker`(Windows는 `Momos.Worker.exe`)다. 재실행하면 기존 설정 파일은 그대로 둔 채 바이너리만 최신으로 교체한다.

스크립트는 Worker를 OS 서비스로도 등록한다 — 아래 자체 업데이트가 동작하려면 종료된 프로세스를 다시 띄워 줄 감시자가 필요하기 때문이다. 두 플랫폼의 기본값은 의도적으로 다르다:

- **Windows** — 기본으로 등록한다(끄려면 `MOMOS_WORKER_SKIP_SERVICE_INSTALL=1`). 관리자 권한 PowerShell에서만 등록되며, 권한이 없으면 등록을 건너뛰고 설치는 계속된다. 서비스 이름은 `MomosWorker`, 실행 계정은 LocalSystem, 시작 유형은 자동이고, 비정상 종료 시 5초·5초·30초 간격으로 재시작한다. 설정 파일은 설치한 사용자 전용 권한으로 기록되므로 스크립트가 LocalSystem에 읽기 권한을 따로 부여한다 — 서비스 계정을 다른 계정으로 바꾸면 그 계정에도 같은 권한을 줘야 한다.
- **Linux** — 기본으로는 등록하지 않는다(`MOMOS_WORKER_INSTALL_SERVICE=1`로 옵트인). `curl | bash` 같은 무인 설치에서 `sudo` 프롬프트가 설치를 멈추게 하지 않기 위해서다. 옵트인하면 root 또는 `sudo`로 `/etc/systemd/system/momos-worker.service`(`Restart=always`, 설치한 사용자로 실행)를 만들고 활성화·시작한다.

### 소스에서 빌드

```bash
git clone https://github.com/iyulab/momos.git
cd momos
dotnet publish src/Momos.Worker -c Release -o <설치할 경로>
```

이 경로는 릴리스 바이너리와 달리 self-contained가 아니라 빌드에 .NET SDK가, 실행에 같은 세대의 .NET 런타임이 필요하다(`global.json`이 고정한 SDK 버전을 따른다).

위 설치 스크립트가 물어보는 값들은 이 경우 Worker의 설정 파일이나 같은 이름의 환경변수로 직접 넣는다.

### 샌드박스 이미지

기본으로 Worker는 검사 명령을 자기 머신의 Docker 컨테이너에서 돌린다. 이미지는
[CodeBeaker](https://github.com/iyulab/code-beaker)가 GHCR에 올린 것(`linux/amd64` · `linux/arm64`)이고, 처음 쓸 때 스스로 받는다.
미러에서 받거나 직접 빌드한 이미지를 쓰려면 설정으로 정한다:

```json
{
  "Momos": {
    "Worker": {
      "Docker": { "ImageRegistry": "registry.example.com/mirror", "ImageTag": "v0.4.0" }
    }
  }
}
```

직접 빌드한 이미지는 `ImageRegistry`를 빈 문자열로 두고 쓴다 — 그 머신의 `codebeaker-dotnet:<ImageTag>`을 찾는다.

### 검사 옆에 띄우는 서비스

프로젝트가 데이터베이스를 쓰면 메모리 대역으로는 제약 조건 · 트랜잭션 · 잠금에서 나는 결함이 보이지 않는다. 설정에 서비스를 적어 두면
검사가 필요할 때 샌드박스 옆에 빈 것을 하나 띄우고, 검사가 끝나면 데이터와 함께 지운다:

```json
{
  "Momos": {
    "Worker": {
      "Docker": {
        "Services": {
          "postgres": {
            "Image": "postgres:17-alpine",
            "Environment": { "POSTGRES_PASSWORD": "throwaway" },
            "Connection": "Host=postgres;Username=postgres;Password=throwaway",
            "ReadyCommand": [ "pg_isready", "-h", "127.0.0.1" ]
          }
        }
      }
    }
  }
}
```

- 이름(여기서는 `postgres`)이 샌드박스 안에서 부르는 호스트 이름이다. 영문자 · 숫자 · 하이픈만 쓴다.
- `Connection`은 검사하는 에이전트에게 그대로 건네진다. 다른 곳에서 쓰는 암호를 넣지 않는다.
- 서비스는 그 샌드박스하고만 통한다. 인터넷 · Worker 머신 · 다른 검사로 나가는 길이 없다.
- `MemoryLimitMB`(기본 2048)와 `StartTimeout`(기본 `00:02:00`, 이미지를 받는 시간은 빼고)을 정할 수 있다. 샌드박스의 메모리와 따로 든다.
- 이미지의 사용 조건은 운영자가 확인한다. 조건에 동의해야 켜지는 이미지는 `Environment`에 그 값을 직접 적는다.
- 샌드박스를 Y-Enclave에서 빌릴 때는 쓸 수 없다.

### 샌드박스를 다른 곳에서 빌리기

검사하는 코드를 Worker 머신에 두지 않으려면
[Y-Enclave](https://www.nuget.org/packages/YEnclave.Client) 설치본을 가리킨다 — 요청마다 엔클레이브 하나를 빌려 그 안에서
명령을 돌리고, 끝나면 지운다:

```json
{
  "Momos": {
    "Worker": {
      "Enclave": {
        "BaseUrl": "https://enclave.example.com/v0/",
        "Preset": "checkup"
      }
    }
  }
}
```

`BaseUrl`이 있으면 켜진다. 그때는 `Preset`과 `ApiKey`도 필수다(키는 환경 변수 `Momos__Worker__Enclave__ApiKey`로 주입한다).
대체 경로는 없다 — 설치본에 닿지 못하거나 프리셋이 요구한 격리보다 약한 격리를 받으면 로컬 컨테이너로 넘어가지 않고 요청이 실패한다.

- **프리셋의 이미지**에는 git과 `sh`, 검사할 프로젝트의 빌드 도구, shell-tunnel 0.36.0 이상이 있어야 한다(그 전 판은 명령 출력에서
  제어 문자를 지운다). 프리셋이 바깥 통신을 막으면 패키지 복원처럼
  네트워크가 필요한 명령은 실패한다.
- **한도**: `CommandTimeout`(명령 하나, 기본 `00:05:00` — 설치본의 상한이 더 짧으면 그것을 따른다), `StartTimeout`(기본 `00:02:00`),
  `Lifetime`(기본 `03:00:00` — Worker가 지우지 못하고 멈췄을 때 엔클레이브가 스스로 끝나는 시간이므로 가장 긴 요청보다 길게 둔다).

배포된 앱을 여는 브라우저는 이 설정과 무관하게 Worker 머신의 Docker에서 돈다.

### 대상 리포

어느 샌드박스를 쓰든 리포는 Worker가 자기 머신에서 받아 묶음 하나로 넣는다(파일로 풀거나 실행하지 않는다). 검사할 커밋의 이력과
거기 붙은 태그만 들어가고 다른 브랜치는 들어가지 않는다. 샌드박스가 리포 호스트에 닿지 않아도 되는 대신
**Worker 머신에 git이 필요하다**.

### 비공개 리포

Worker는 자격증명을 따로 저장하지 않는다. 대상 리포는 Worker가 자기 머신에서 받는데, 운영자가 허용한 리포면
**자기가 실행되는 계정의 git 설정**(`git credential fill` — 그 계정에 구성된 credential helper)에 그 호스트의 자격증명을
묻고, 답이 있으면 그 clone 명령 하나에만 환경변수로 넘긴다. 자격증명은 샌드박스에 들어가지 않는다. 허용 목록은 기본으로 비어 있다 — 리포 URL은 프로젝트를 등록한
쪽이 정하므로, 목록 없이 자격증명을 넘기면 프로젝트를 등록할 수 있는 누구든 Worker 계정이 읽을 수 있는 리포를 읽게 만들 수
있기 때문이다:

```json
{
  "Momos": {
    "Worker": {
      "Checkout": {
        "CredentialedRepositories": [ "https://github.com/acme/", "https://github.com/other/app" ]
      }
    }
  }
}
```

항목은 HTTPS URL이다 — `/`로 끝나면 그 소유자 아래 전부, 아니면 그 리포 하나(`.git` 유무 무관). 형식이 틀린 항목이 있으면
부팅 시 실패한다. 목록에 없는 리포는 자격증명 없이 clone한다.
자격증명은 체크아웃의 git 설정이나 원격 URL에 남지 않고,
URL의 호스트가 아닌 곳(리다이렉트 등)이나 평문 HTTP로는 건네지지 않는다. 조회는 비대화식이라 저장된 자격증명이 없으면
프롬프트를 기다리지 않고 익명으로 clone한다.

서비스로 실행할 때는 **그 서비스 계정**에 자격증명이 있어야 한다 — Windows 서비스의 기본 계정 LocalSystem에는 설치한
사용자의 자격증명(Git Credential Manager 등 사용자별 저장소)이 보이지 않는다. 비공개 리포를 검사하려면 서비스 계정을
자격증명을 가진 계정으로 바꾸거나, 그 계정에 읽기 전용 토큰을 구성한다. 자격증명의 권한 범위가 곧 Worker가 읽을 수 있는
범위이므로, 검사할 리포만 읽을 수 있는 토큰을 권한다. SSH URL과 git 서브모듈·LFS 객체는 지원하지 않는다.

새 버전은 `worker-v*` 형태의 태그(예: `worker-v0.1.0`)로 릴리스된다 — Host(컨테이너 배포)와는 독립된 버전 계열이다.

설치 스크립트로 최신 바이너리를 받는 것과, Worker가 새 버전을 스스로 내려받아 교체하는 것은 별개다 — 후자는 `Momos:Worker:SelfUpdate:Enabled`(기본값 `false`)로 켠다. 꺼져 있으면 Worker는 업데이트가 있음을 로그에 남길 뿐 아무것도 하지 않는다. 켜면 업데이트를 스테이징한 뒤 스스로 종료하는데, 종료 후 다시 뜨는 것은 전적으로 그 프로세스를 감시하는 쪽(Windows Service, systemd 등, 위 "Worker 설치" 참고)의 재시작 몫이다 — 그런 감시가 없는 머신에서 켜두면 첫 업데이트 힌트에 Worker가 영영 내려간다. 그래서 이 값은 Host 쪽 설정으로 원격 전환할 수 없고, 서비스 등록이 끝난 뒤 운영자가 그 머신에서 직접 켜는 배포 결정으로 남아 있다.

### 화면을 샌드박스 안에서 검사하기

브라우저에서 열리는 화면이 있는 리포면 검사가 앱을 샌드박스 안에서 직접 띄우고 브라우저로 써 본다. 살펴볼 영역의 절반은 화면에 쓴다.
브라우저 컨테이너는 샌드박스의 네트워크 안에서 돌아 그 `localhost`만 열고, 앱은 화면을 쓰는 동안에만 떠 있다. 확인마다 다시 띄우므로 앞의
확인이 바꾼 데이터가 남지 않는다. 허용 목록이나 계정은 필요 없다.

- 끄려면 `Momos:Worker:Web:Sandbox`를 `false`로 둔다. 브라우저는 샌드박스와 따로 메모리를 2GB까지 쓰고, 이미지를 처음 쓸 때 받는다.
- 앱을 띄우지 못하거나 브라우저를 열지 못하면 화면 영역도 코드를 읽는 방식으로 검사한다.
- 엔클레이브에서는 아직 되지 않는다.
- 아래의 배포된 앱을 열 수 있으면 그 앱을 쓰고, 샌드박스에서 따로 띄우지 않는다.

### 배포된 앱을 브라우저로 검사하기

프로젝트에 `deploymentUrl`이 있으면 Worker는 리포 검사에 더해 그 앱을 브라우저로 직접 써 볼 수 있다. 주소는 프로젝트를
등록한 쪽이 정하므로, 운영자가 허용한 앱만 연다 — 목록은 기본으로 비어 있다:

```json
{
  "Momos": {
    "Worker": {
      "Web": {
        "Targets": [
          {
            "Origin": "https://dev.example.com",
            "AlsoAllowed": [ "https://login.example.com" ],
            "Secrets": { "QA_USER": "qa@example.com", "QA_PASSWORD": "<검사 전용 계정의 암호>" }
          }
        ]
      }
    }
  }
}
```

- `Origin`은 스킴·호스트·포트다. `deploymentUrl`의 origin이 이것과 같은 프로젝트만 해당한다. Worker와 같은 머신에서 도는
  앱은 `http://host.docker.internal:<포트>`로 적는다.
- `AlsoAllowed`에는 앱이 쓰는 다른 origin(로그인 화면, CDN)을 적는다. 여기에 없는 곳으로 가는 요청은 브라우저가 막는다.
- `Secrets`는 에이전트가 **이름으로** 입력하는 값이다 — 브라우저가 실제 값을 채우고 자기 출력에서 가린다. 이름은 대문자·
  숫자·`_`, 값은 영문자·숫자와 `. _ ~ @ -`만 쓸 수 있다(그 밖의 글자는 이스케이프되어 가려지지 않는다). 리포트에 값이
  실리지 않게 하는 장치일 뿐 에이전트에게서 숨기는 장치는 아니므로, **검사 전용 계정**만 쓰고 환경 변수
  (`Momos__Worker__Web__Targets__0__Secrets__QA_PASSWORD`)로 주입한다.

브라우저는 검사마다 새 컨테이너(Playwright MCP, `Image`로 바꿀 수 있고 기본값은 다이제스트로 고정)에서 돌고 끝나면 지워진다.
Docker가 필요하며 이미지(약 460MB)는 처음 쓸 때 받는다. 에이전트는 허용된 앱의 화면을 사용자처럼 조작하므로 **앱의 데이터가
바뀔 수 있다** — 운영 환경이 아니라 개발·스테이징 환경을 적는다. 주소 허용 목록은 실수를 막는 장치이지 보안 경계가 아니다.
신뢰하지 않는 앱을 검사한다면 대상에만 닿는 Docker 네트워크를 만들어 `Momos:Worker:Web:Network`에 적는다.

허용한 앱인데 브라우저를 열지 못하면 검사는 실패한다(`failureCause` = `Environment`). 허용하지 않은 주소면 리포만 검사하고,
결과서의 도구 호출 기록에 `OpenBrowser` 실패로 남긴다.

## 문서

- [범위](docs/scope.md) — In / Out
- [아키텍처](docs/architecture.md) — 시스템 경계, 데이터 흐름
- [통합 계약](docs/integration-contract.md) — 외부 시스템이 Momos를 호출하는 방법
- [검사 축](docs/checkup-axes.md) — 정적 품질 검사가 판정하는 것과 그 기준
- [용어집](docs/glossary.md)

정체성·원칙·개선 프로토콜은 [CLAUDE.md](CLAUDE.md)/[AGENTS.md](AGENTS.md) 참고 — 이 리포에서 작업하는
사람과 AI 에이전트 모두에게 적용되는 1페이지 요약이다.

## 라이선스

[AGPL-3.0](LICENSE)
