상태: 이 문서는 현재 구현을 기술한다.

# 통합 계약

외부 시스템(CI/CD 파이프라인, 다른 도구)이 Momos를 호출할 때 지켜야 할 계약이다.

## 원칙

- 통합은 API를 통해서만 이뤄진다. Momos는 대상 리포에 어떤 파일도 요구하지 않는다(비침습성).
- 프로젝트 선언(목적·비전·범위)은 Host의 `Projects` 엔티티에 API로 등록한다.
- 검사는 신청서 제출로 트리거되며, 결과는 검사 결과서로 돌아온다.
- 후속 조치가 필요한 지적은 Momos 내부에서 추적되지 않는다 — 호출하는 쪽이 docket 또는 GitHub Issues 등 자신의 이슈 관리 도구로 가져가야 한다.

## 인증

`GET /health`를 뺀 모든 호출은 `Authorization: Bearer <키>`가 필요하다. 호출자는 셋이다.

| 호출자 | 키 | 할 수 있는 일 |
|---|---|---|
| 운영자 | Host 설정 `Momos:Host:OperatorAuth:ApiKey` | 프로젝트와 통합 클라이언트를 등록하고, 모든 프로젝트를 다룬다. Worker 전용 호출은 하지 못한다 |
| 통합 클라이언트(CI·대시보드·에이전트 등) | 운영자가 발급한 토큰(`mtk_…`) | **허용된 프로젝트**의 요청·결과·모델·교정·지식. 프로젝트 하나만 허용할 수도, 여럿을 허용할 수도 있다 |
| Worker | Host 설정 `Momos:Host:WorkerAuth:Keys:<이름>` — Worker마다 하나 | 아래 「Worker 계약」의 호출, `GET /projects/{id}`, `POST /projects/{id}/knowledge/query` |

- 키가 없거나 틀리면 `401`, 키는 맞지만 허용되지 않은 호출이면 `403`이다. 둘 다 본문을 검증하기 전에 정해진다.
- 통합 클라이언트에게 허용되지 않은 프로젝트와 존재하지 않는 id는 똑같이 `403`이다 — 거절로 무엇이 존재하는지 알 수 없다. 아래에서
  「없으면 `404`」라고 적은 것은 운영자와 Worker가 받는 응답이다.

통합 클라이언트는 운영자가 관리한다.

- **등록** — `POST /integration-clients`: `name`(필수), `projectIds`(선택). `201 Created`와 `{client, token}`. **토큰은 이 응답에서 한 번만
  보인다** — Host는 해시만 저장한다. 없는 프로젝트가 들어 있으면 `400`.
- **허용 프로젝트 바꾸기** — `PUT /integration-clients/{id}/projects`: `projectIds`(필수)로 목록 전체를 바꾼다. 빈 목록은 모두 거둔다.
- **토큰 재발급** — `POST /integration-clients/{id}/token`: 새 토큰을 돌려주고 이전 토큰은 바로 무효가 된다.

## 엔드포인트

| Method | Path | 설명 |
|---|---|---|
| `POST` | `/projects` | 프로젝트를 등록한다(이름·목적·비전·범위 등 선언 정보 포함). |
| `GET` | `/projects` | 호출자가 다룰 수 있는 프로젝트를 등록 순으로 조회한다(운영자는 전부, 통합 클라이언트는 허용된 것만). |
| `GET` | `/projects/{id}` | 등록된 프로젝트를 조회한다. |
| `POST` | `/projects/{id}/inspection-requests` | 해당 프로젝트에 대한 검사를 신청한다. |
| `GET` | `/inspection-requests/{id}` | 검사 신청서와 그 현재 상태(대기/실행 중/완료/실패)를 조회한다. |
| `GET` | `/inspection-requests/{id}/report` | 검사 신청서에 대한 검사 결과서를 조회한다. |
| `POST` | `/projects/{id}/analysis-requests` | 프로젝트 모델을 만들 분석을 요청한다(`commitRef` 선택). |
| `GET` | `/analysis-requests/{id}` | 분석 요청과 그 현재 상태를 조회한다. |
| `POST` | `/projects/{projectId}/checkups` | 프로젝트의 검진을 시작한다 — 검사 프로그램(설계 분석 · 정적 품질)마다 요청 하나를 큐에 올린다. |
| `GET` | `/checkups/{id}` | 검진과 검진 항목별 진행 상태를 조회한다. |
| `GET` | `/checkups/{id}/report` | 끝난 검진의 결과지를 마크다운 문서 트리로 조회한다. |
| `GET` | `/projects/{projectId}/checkups` | 프로젝트의 검진 목록을 최신순으로 조회한다. |
| `GET` | `/projects/{id}/model` | 프로젝트의 최신 모델(구성 요소·관계·패턴·결정·의도·흐름·불변식·목차·분석 범위·진술)을 조회한다. |
| `GET` | `/projects/{id}/model/report` | 최신 모델의 딥 리포트를 마크다운 문서 트리로 조회한다. |
| `GET` | `/projects/{id}/model/diff` | 두 모델 버전 사이에 달라진 것을 조회한다. |
| `POST` | `/projects/{id}/model/claims/{claimKey}/corrections` | 최신 모델의 한 진술에 개발자 판정을 기록한다. |
| `POST` | `/projects/{id}/knowledge/documents` | 프로젝트 지식에 문서(요구사항·설계 메모 등)를 등록한다. 검사 에이전트가 조회하는 맥락이 된다. |
| `POST` | `/projects/{id}/knowledge/query` | 프로젝트 지식을 의미 검색한다. |
| `GET` | `/workers` | Worker마다 마지막으로 다녀간 때·판·닿을 수 있는 곳·돌리는 중인 요청을 조회한다(운영자). |
| `POST` | `/integration-clients` | 통합 클라이언트를 등록하고 토큰을 발급한다(운영자). |
| `GET` | `/integration-clients` | 통합 클라이언트 목록을 조회한다(운영자, 토큰은 포함하지 않는다). |
| `PUT` | `/integration-clients/{id}/projects` | 클라이언트에 허용할 프로젝트를 정한다(운영자). |
| `POST` | `/integration-clients/{id}/token` | 토큰을 재발급한다(운영자). |
| `DELETE` | `/integration-clients/{id}` | 클라이언트와 그 토큰을 없앤다(운영자). |
| `GET` | `/health` | Host 프로세스가 요청을 받는지 확인한다(`{"status":"ok"}`). |

Development 환경에서만 OpenAPI 문서(`/openapi/v1.json`)가 노출된다 — 계약의 일부가 아니며, 이 문서가 정본이다.

검사 신청서 제출은 실행 노드(Worker)에 의해 실제로 처리된다 — 신청서는 대기 → 실행 중 → 완료(또는 실패)로 전환되며, 완료되면 결과서 조회가 실제 내용을 반환한다. Worker는 대상 리포를 체크아웃하고 실행 샌드박스 안에서 명령을 실제로 실행하며 재현한 것만 보고한다 — 아무것도 재현하지 못하면 결과서는 정직하게 지적 0건으로 완료된다(근거 없는 지적을 내놓지 않는다는 원칙에 따른 결과이지, 검사 도구가 미연결된 상태의 placeholder가 아니다). 결과서는 실제로 무엇을 실행했는지 보여주는 `toolCalls` 트레이스도 함께 담아, 호출하는 쪽이 "정말 아무것도 발견하지 못함"과 "탐색이 코드에 도달조차 못함"을 구분할 수 있게 한다. 결과서의 `incompleteReason`은 시간 · 토큰이 다하거나 모델이 느려 보지 못한 것을 적는다 — 값이 있으면 지적이 적은 것을 «문제가 적다»로 읽으면 안 된다. 끝까지 봤거나, 이 값을 보내지 않는 옛 Worker의 결과서면 `null`이다.

JSON 필드 이름은 camelCase이고, enum 값은 PascalCase 문자열로 오간다(예: `"Pending"`, `"Analysis"`, `"Fact"`,
`"Corrected"`). 검사 신청서와 분석 요청의 응답은 같은 모양이며 `kind` 필드(`Inspection` 또는 `Analysis`)로
구별된다.

실패한 요청은 이유 문장 `failureReason`과 원인 분류 `failureCause`를 함께 갖는다. `Environment`는 Worker의 머신이나 그것이 기대는
것(샌드박스 런타임·네트워크·모델 서버)의 문제라 같은 요청이 나중에는 성공할 수 있고, `SandboxPolicy`는 Worker에게 허용되지 않은 것(격리 없는
실행, 운영자가 자격증명을 주지 않은 리포 — 서버가 «없는 리포»와 «볼 수 없는 리포»를 구별해 주지 않으므로 잘못 적은 주소도 여기에 든다), `TargetRepository`는 요청이
가리킨 커밋·태그·브랜치가 그 리포에 없는 것이다. Momos가 원인을 알지 못하면 `Unclassified`이며 문장에서 짐작하지 않는다. 실패하지 않은 요청과
이 분류가 생기기 전에 실패한 요청은 `null`이다.

`worker`는 그 요청을 쥐고 있거나 마지막으로 쥐었던 Worker의 이름이다(Host 운영자가 붙인 이름, 아직 아무도 가져가지 않았으면 `null`). `claim`은 지금까지
가져간 횟수다.

## 요청 본문

필드가 전부 선택인 요청은 본문 없이 보내도 된다(모든 필드를 생략한 것과 같다). 필수 필드를 빼거나 `null`로 보내면 `400`이고, 무엇이
빠졌는지는 응답의 `detail`에 있다.

- **프로젝트 등록** — `POST /projects`:
  - 필수: `name`, `purpose`, `vision`, `scope`(비어 있으면 `400`).
  - 선택: `repositoryUrl`(검사가 체크아웃할 리포 — 분석 요청과 `commitRef`에 필요), `deploymentUrl`(배포된 앱 주소 —
    Worker 운영자가 허용한 앱이면 검사가 브라우저로도 써 본다. 허용하지 않았으면 리포만 검사하고 결과서의 도구 호출 기록에
    `OpenBrowser` 실패가 남는다. README 「배포된 앱을 브라우저로 검사하기」). 비공개 리포는 그 요청을 처리하는 Worker의 운영자가 허용한 경우에만 체크아웃된다(README
    「비공개 리포」) — 허용되지 않았으면 요청은 체크아웃 단계에서 실패하고 `failureReason`에 git의 오류가 담긴다.
  - 선택: `reportLanguage`(`en`·`ko` — 이 프로젝트 검진 리포트의 기본 언어, 지원하지 않는 값은 `400`).
  - 선택, 셋이 함께: `appInstallerUri`, `appInstallPlatform`, `appInstallLaunchCommand`(하나라도 있으면 셋 다 있어야 하며
    아니면 `400`), 그리고 `appInstallArgs`. 설치형 앱 자료이며 현재 Worker는 아직 사용하지 않는다.
  - 성공하면 `201 Created`와 프로젝트(`id` 포함), `Location: /projects/{id}`.
- **검사 신청** — `POST /projects/{id}/inspection-requests`: `focus`(선택, 에이전트에게 줄 중점 — 예: "로그인 흐름"),
  `commitRef`(선택, 체크아웃할 커밋·브랜치·태그 — 프로젝트에 `repositoryUrl`이 없으면 `400`). 프로젝트가 없으면 `404`.
- **분석 요청** — `POST /projects/{id}/analysis-requests`: `commitRef`(선택). 응답은 아래 「프로젝트 모델」 참고.
- **검진 시작** — `POST /projects/{projectId}/checkups`: `commitRef`(선택), `language`(선택, `en`·`ko` — 생략하면 프로젝트의
  `reportLanguage`, 그것도 없으면 Host 기본값). 지원하지 않는 언어는 `400`, 프로젝트에 `repositoryUrl`이 없어도 `400`, 프로젝트가
  없으면 `404`. 성공하면 `201 Created`와 검진(`id`·`language`·`status`·`exams` 포함), `Location: /checkups/{id}`.
  검진의 `status`는 `Running`(아직 진행 중)·`Completed`(모든 검진 항목이 끝남), 검진 항목(`exams[]`)의 `status`는 `Pending`(아직 실행 전)·
  `Running`(Worker가 실행 중)·`Completed`(끝까지 실행됨)·`Partial`(결과는 냈지만 예산 등으로 일부가 잘림, 이유는 `reason`)·`NotRun`(결과 없음, 이유는 `reason`)이다.
  `baseCommit`은 이 검진의 모든 검사가 읽는 커밋이다 — 먼저 체크아웃한 검사가 정한다.
  `GET /checkups/{id}`는 검진 하나(없으면 `404`), `GET /projects/{projectId}/checkups`는 최신순 목록(프로젝트가 없으면 `404`)이다.
  `GET /checkups/{id}/report`는 결과지 `{checkupId, language, documents: [{path, content}]}`(첫 문서가 `index.md`, 경로는 서로
  상대 링크로 이어진다)이고, 검진이 아직 진행 중이면 `409`, 없으면 `404`다. 설계 분석이 실행되지 않은 검진도 결과지가 있다 —
  실행되지 않은 이유를 적는다. 페이지 구성은 [아키텍처](architecture.md)의 「검진 결과지」 참고.
  분석·검사 요청 응답에는 그 요청이 쓸 리포트 언어 `language`(없으면 `null`)가 함께 담긴다.
- **지식 문서 등록** — `POST /projects/{id}/knowledge/documents`: `{title, content}`. 성공하면 `201 Created`와
  `{documentId}` — 문서 하나를 다시 읽는 경로는 없으므로 `Location`은 없다. 둘 중 하나라도 비었으면 `400`, 프로젝트가 없으면 `404`,
  임베딩 서비스가 답하지 않으면 `503`(나중에 다시 부른다).
- **지식 검색** — `POST /projects/{id}/knowledge/query`: `{query, maxResults}`(`maxResults` 기본 5). `200`과
  `{snippets: [{content, score}]}`. 프로젝트가 없으면 `404`, 임베딩 서비스가 답하지 않으면 `503`.

## 프로젝트 모델

분석 요청은 검사 신청서와 같은 큐에서 Worker가 가져가 처리한다. 분석은 결정적 추출로 골격을 만든 뒤 언어 모델 패스가
그 위에 제안한다. 결정적 추출은 대상 커밋의 .NET 프로젝트 파일(`*.csproj`)에서 프로젝트(구성 요소)와 프로젝트 참조(관계)를 추출하고, 각각을
코드 근거가 붙은 `Fact` 진술로 뒷받침한다. 구성 요소마다 대상 커밋에서 거슬러 올라간 git 이력으로 `History` 진술을
더한다 — 프로젝트 디렉터리 아래를 바꾼 커밋 수와 가장 최근 변경의 날짜·제목, 그리고 커밋 메시지가 구성 요소 이름을
(대소문자를 가려, 더 긴 이름의 일부가 아닌 온전한 이름으로) 언급한 커밋. 근거는 가장 최근 커밋 최대 5개의 `Commit`
sha다. 인용한 제목은 커밋 자신의 문장일 뿐 변경 이유에 대한 Momos의 추정이 아니다. 분석은 무엇을 읽었고 무엇을
읽지 않았는지도 분석 범위(`coverage`)로 기록한다 — 읽지 못한 프로젝트 파일, 읽지 않는 소스 코드, .NET이 아닌 빌드.
언어 모델 패스는 목차(`outline`)의 장을 정하고, 장마다 진술과 요소(흐름·불변식·패턴·결정·의도, 구성 요소의 책임)를
제안한다. 대상 커밋에서 근거가 확인된 제안만 들어가며 그 진술의 `origin`은 `Synthesized`다. 합성 `Code` 근거는 기호가
필수이고 합성 경로는 `Finding` 근거를 내지 않는다. 합성이 꺼져 있거나 실패하면 결정적 모델만 제출된다(흐름·불변식·목차는
빈 목록, 실패 사유는 분석 범위에). 증분 분석은 아직 구현되지 않았다.

- **분석 요청** — `POST /projects/{id}/analysis-requests`는 `201 Created`와 요청(`kind: "Analysis"`)을 돌려준다.
  프로젝트가 없으면 `404`, 프로젝트에 `repositoryUrl`이 없으면 추출할 대상이 없으므로 `400`이다. 상태는 검사 신청서와
  같이 `Pending` → `Running` → `Completed`(또는 `Failed`, 이유는 `failureReason`)로 전환된다.
  `GET /analysis-requests/{id}`는 검사 신청서의 id에는 `404`를 돌려준다.
- **모델 버전** — 분석이 완료될 때마다 새 모델 버전(`modelVersion`, 1부터 증가)이 만들어진다. 같은 커밋을 다시
  분석해도 새 버전이다. `GET /projects/{id}/model`은 최신 버전을 돌려주고, 아직 모델이 없으면 `404`다.
  응답의 `knowledgeIndexedAt`은 지식 검색 색인이 이 모델을 따라잡은 시각(ISO-8601)이고, 아직이면 `null`이다 — 모델은 제출 즉시 읽히지만
  지식 검색에의 반영은 백그라운드에서 뒤따른다.
- **진술** — 각 진술은 안정된 `key`, 등급 `tier`(`Fact`·`History`·`Assessment`), `statement`, 근거 목록
  `evidence`(`kind`: `Code`·`Commit`·`PullRequest`·`Issue`·`Finding`·`Claim`), `confidence`(`High`·`Medium`·`Low`), 생성 방식 `origin`(`Deterministic`·`Synthesized` — 제출에 필수),
  판정 상태 `status`(`Proposed`·`Confirmed`·`Disputed`·`Corrected`)와 `correction`·`correctedAt`을 갖는다. 근거 없는
  진술은 받아들여지지 않는다. 근거는 종류마다 그것을 찾아갈 식별자를 가져야 한다 — `Code`는 `path`, `Commit`은 `sha`,
  `PullRequest`·`Issue`는 `url`, `Finding`은 `inspectionRequestId`, `Claim`은 같은 모델 안의 `claimKey`. 구성 요소·패턴·결정·
  의도의 id는 모델 안에서 유일해야 하고, 관계와 패턴이 가리키는 구성 요소는 모델 안에 있어야 한다. 다른 진술을 `Claim` 근거로 인용하는 진술의 `confidence`는 인용한 진술 중 가장 낮은 것을 넘을 수 없다. 재현 결함(`Finding`) 근거가 있어도 이 상한은 그대로 적용된다. 진술끼리 순환 인용할 수 없다. 이유(`rationale`)를 적은 결정은 `History` 등급 진술을 하나 이상 가져야 하며, 이유가 비어 있을 수 없다. 어긋나면 `400`이다. 결정(decision)의 이유가 기록되지 않았으면 `rationale`은 지어낸 값이 아니라
  `unrecorded`다.
- **흐름·불변식·목차·분석 범위** — 흐름은 순서 있는 단계(`steps: [{componentId?, claimKey}]`), 불변식은 `statement`·자유
  분류 `kind`·대상 구성 요소 `appliesTo`를 갖고, 둘 다 진술을 하나 이상 가져야 한다. 흐름 단계와 불변식 대상은 모델 안을
  가리켜야 한다. 목차의 장(`outline: [{id, path, title, purpose, ownerSummaryClaims, blocks}]`)은 리포트 한 페이지다 —
  `path`는 리포트 루트의 소문자 파일 이름(`[a-z0-9][a-z0-9-]*.md`, 64자 이내, `index.md`·`unknowns.md` 제외)이고 장마다
  달라야 하며, `title`은 80자·`purpose`는 200자 이내다(제목과 목적은 주장이 아니다 — 주장은 진술로). 블록
  (`{kind, ref}`, `kind`: `Claim`·`Component`·`Pattern`·`Decision`·`Intent`·`Flow`·`Invariant`·`Map`)은 모델 안의
  그 종류를 가리켜야 한다 — `Map`은 구조 도식이고 `ref`가 `*`면 전체, 구성 요소 id면 그 구성 요소와 직접 이웃이다. 장은 진술이 없어도 된다(리포트가 근거를 찾지 못했다고 쓴다). 분석 범위(`coverage`)는 읽은 영역
  (`analyzed: [{area, detail}]`)·읽지 않은 영역(`notAnalyzed: [{area, reason}]`)·분석 중 폐기한 제안의 사유별 수
  (`rejected: [{reason, count}]`, 수는 1 이상)·생성기(`generator: {model, promptVersion}` — 언어 모델 패스를 돌린 모델 id와 프롬프트 버전, 결정적 분석만이면 `null`)다. 분석 범위의 텍스트(영역·설명·사유)는 뒷받침하는 진술 없이 리포트에 실리므로 각각 200자 이내다.
  분석 범위를 기록하기 전에 만들어진 모델 버전은 `coverage`가 `null`이다. 어긋나면 `400`이다.
- **딥 리포트** — `GET /projects/{id}/model/report`는 `{modelVersion, baseCommit, documents: [{path, content}]}`를
  돌려준다. `documents`는 마크다운 문서 트리다 — `index.md`가 요약이고(미지 항목 수와 개발자가 판정한 진술 수 — 검증된 지표가
  아니다 — 를 싣는다), `unknowns.md`는 항상 있다(분석하지 않은 영역, 이유가 기록되지 않은 결정과 아직 판정되지 않은
  낮은 신뢰도 해석을 질문으로 — 답하는 길과 함께 —, 반박된 진술, 근거 없는 장, 분석 중 폐기한 것 — 개발자가 판정했는데 문장이 다시 쓰인 진술도 여기서 다시 묻는다). `changes/index.md`도 항상 있고, 바로 앞 모델 버전과 무엇이 달라졌는지 담는다(첫 버전이면 비교할 것이 없다고 쓴다). 모델에 목차가
  있으면 장마다 루트에 한 페이지(`<path>`)가 생기고 `index.md`는 장 목록이 된다. 목차가 없으면 `index.md`가 구조 도식·
  구성 요소 목록 등을 담는다. `components/*.md`와 `claims/*.md`가 구성 요소·진술 하나씩을 담으며, 문서 사이의 링크는
  모두 상대 경로다. 줄 끝은
  LF이고 출력은 플랫폼과 무관하게 같다. 파일 이름은 id가 소문자·숫자·`.`·`_`·`-`로만 된 짧은 값이면 그대로 쓰고,
  그렇지 않으면 읽을 수 있는 슬러그에 원래 id의 짧은 해시를 붙인다. 문서 하나만 원하면 `index.md`를 읽는다. 프로젝트나
  모델이 없으면 `404`다. 리포트 본문은 영어로 렌더링된다. 진술 페이지의 제목은 진술 문장이다(80자가 넘으면 줄여 쓰고
  본문에는 전문). 진술·교정문 같은 자유 텍스트는 마크다운으로 넣되 raw HTML은 문자 그대로 보인다 — 코드 스팬 밖의
  `&`·`<`·`>`는 이스케이프된다.
- **버전 비교** — `GET /projects/{id}/model/diff`는 두 모델 버전의 차이를 돌려준다(쿼리 `from`·`to`). `to`를 생략하면 최신, `from`을
  생략하면 `to` 바로 앞 버전이다. 없는 버전이거나 앞 버전이 없으면 `404`, `from`이 `to`보다 이르지 않으면 `400`이다. 비교는 분석이
  결정적으로 매기는 식별자(요소 id, 진술 `key`, 관계의 양 끝과 종류, 장의 `path`)로만 하고, 식별자가 달라진 것을 추측으로 짝짓지 않는다.
  응답은 `fromVersion`·`fromCommit`·`toVersion`·`toCommit`과 다음 목록이다 — 요소의 `addedElements`·`removedElements`
  (`{kind, id, label}`)·`changedElements`(`{kind, id, label, fields: [{field, before, after}]}`), 진술의 `addedClaims`·`removedClaims`
  (`{key, tier, statement}`)·`restatedClaims`(`key`는 같고 문장이 바뀐 것, `{key, before, after, earlierStatus}` — 이전 판정은 새
  문장으로 이어지지 않는다)·`regradedClaims`(문장은 같고 등급이나 신뢰도가 바뀐 것), 새 결정 중 이유가 기록되지 않은
  `newUnrecordedDecisions`와 이유가 새로 기록된 `rationalesRecorded`, 분석하지 않은 영역의 `gapsOpened`·`gapsClosed`(어느 한쪽이 분석 범위를
  기록하지 않았으면 `null`), 장의 `sectionsAdded`·`sectionsRemoved`.
- **교정** — `POST /projects/{id}/model/claims/{claimKey}/corrections`의 본문은 `{status, correction}`이다. `status`는
  `Confirmed`·`Disputed`·`Corrected` 중 하나이고, `Proposed`면 `400`, `Corrected`인데 `correction`이 비어 있으면
  `400`이다. `claimKey`가 최신 모델에 없으면 `404`이며, 성공하면 갱신된 진술을 돌려준다. 원래 진술은 고쳐지거나
  지워지지 않고 판정이 그 옆에 기록된다. 판정은 재분석된 진술의 문장이 이전과 똑같을 때만 다음 모델 버전으로
  이어지고, 문장이 달라지면 `Proposed`로 다시 시작한다. 판정이 기록되면 모델의 `knowledgeIndexedAt`은 `null`로
  돌아가고, 지식 검색에 판정이 반영되면 다시 채워진다.
- **검사와의 관계** — 모델 진술(교정 포함)은 프로젝트 지식으로 색인되어, 검사 에이전트가 기존 지식 조회로 읽는다.
  교정이 있으면 에이전트는 그것을 의도된 설계로 보고 동작을 판단한다. 모델 진술은 검사의 맥락일 뿐 지적의 근거가
  아니다 — 지적은 여전히 재현한 명령 출력을 근거로 가진다.

### Worker 계약

Worker 전용 엔드포인트는 `Authorization: Bearer`로 보내는 그 Worker의 키로 보호된다(없거나 틀리면 `401`).

- Worker는 `POST /inspection-requests/claim-next`로 대기 중인 요청 하나를 가져간다(본문 `{protocolVersion, workerVersion, repositories, origins}`).
  `repositories`는 자격증명이 있는 리포(빗금으로 끝나면 그 아래 전부), `origins`는 브라우저로 열 수 있는 앱의 origin이다. Host는 가장 오래된
  요청부터 보되, 그 요청에 더 맞는 Worker가 살아 있으면(`ReclaimTimeout` 안에 다녀갔으면) 그 Worker에게 남겨 둔다 — 리포에 닿는 것이 브라우저보다
  앞선다. 더 맞는 Worker가 없으면 먼저 온 쪽이 가져간다. 그래서 아무도 자격증명을 신고하지 않은 비공개 리포는 체크아웃에서 실패한다.
  응답은 항상 `200`이고 `{request, updateRequired, recommendedWorkerVersion}`이다 — 가져갈 것이 없거나 Worker의 프로토콜이
  지원되지 않으면 `request`는 `null`이며 둘은 `updateRequired`로 구별된다. 가져간 요청은 `Running`이 되고,
  `Momos:Host:InspectionClaim:ReclaimTimeout`(기본 20분) 동안 결과도 처리 중 알림(아래 `heartbeat`)도 오지 않으면 다음 `claim-next`가 다시 가져갈 수 있다. 같은 요청은 `Momos:Host:InspectionClaim:MaxClaims`(기본 3)번까지만 가져갈 수 있다 — 그만큼 가져간 뒤에도
  결과 없이 다시 `ReclaimTimeout`이 지나면 `claim-next`가 그 요청을 사유와 함께 `Failed`로 끝낸다(Worker가 계속 멈추는 요청이
  무한히 다시 돌며 검진을 `Running`에 붙잡아 두지 않게).
- 가져간 요청에 대한 호출은 모두 응답의 `claim` 번호를 `?claim=<번호>`로 되돌려 보낸다(없으면 `400`). 그 번호로 그 Worker가 지금 쥐고 있을 때만
  받아들이고, 다시 나간 요청이면 `409`다 — 늦게 끝난 Worker가 남의 요청을 끝내지 못한다. `409`를 받은 Worker는 하던 일을 멈춘다.
- 일을 하는 동안 Worker는 `POST /inspection-requests/{id}/heartbeat`(본문 없음)로 요청이 아직 처리 중임을 알린다(기본 5분마다,
  `Momos:Worker:Pull:HeartbeatInterval`). `Running`인 요청이면 `204`와 함께 가져간 시각이 갱신되어 `ReclaimTimeout`이 그때부터 다시 센다.
  요청이 `Running`이 아니면 `409`, 모르는 요청이면 `404`, Worker 키가 없으면 `401`이다.
- 검사를 마친 Worker는 결과서를 `POST /inspection-requests/{id}/report`로 제출한다(`{findings, toolCalls, incompleteReason}`).
  `incompleteReason`은 시간 · 토큰 · 모델이 다해 보지 못한 것과 그 까닭이고, 끝까지 봤으면 `null`이다(생략할 수 있다).
  지적의 `category`는 `FunctionalDefect` · `UxConsistency` · `OpenQuestion`이다. `OpenQuestion`은 결함이 아니라 물음이다 — 프로젝트가 그렇게 하는 것은
  재현됐지만, 그러면 안 된다고 적은 글을 리포에서 찾지 못했다. 답은 프로젝트의 사람이 정한다.

- 분석하는 Worker는 앞 판의 모델을 `GET /projects/{id}/model`로 읽어, 여전히 맞는 항목을 같은 id와 `key`로 다시 낸다.
- 분석을 마친 Worker는 모델을 `POST /analysis-requests/{id}/model`로 제출한다. 목록 필드(`components`·`relations`·
  `patterns`·`decisions`·`intents`·`flows`·`invariants`·`outline`·`claims`)나 `coverage` 객체(그 안의 세 목록 포함)를
  빠뜨리거나 `baseCommit`이 비어 있으면 `400`이고(보고할 것이 없으면 빈 목록을 보낸다), 진술의 `tier`·`confidence`·
  `origin`이나 블록의 `kind`를 빠뜨려도 `400`이다. 근거 규칙을 어긴 진술도 `400`이다. 요청이 `Running`이 아니거나 검사 신청서의 id면 `409`,
  성공하면 `201 Created`로 요청이 `Completed`가 된다. 반대로 분석 요청의 id로 검사 결과서를 제출하면 `409`다.
- 검진에 속한 검사(`Analysis` · `StaticQuality`)를 가져간 Worker는 체크아웃한 뒤 `POST /inspection-requests/{id}/commit`에 `{commit}`(온전한
  커밋 id)을 보내고, 응답의 `{commit}`을 읽는다. 같은 검진의 다른 검사가 먼저 정한 커밋이 있으면 그것이 돌아온다 — 그 사이 브랜치가
  움직여도 한 결과지가 두 커밋을 말하지 않는다. 검진에 속하지 않은 요청이면 보낸 값이 그대로 돌아온다.
- 정적 품질 검사를 마친 Worker는 `POST /exam-requests/{id}/results`로 제출한다: `{baseCommit, results, followUps, measurements}`.
  - `results[]`는 [검사 축](checkup-axes.md)마다 하나까지 — 빠진 축은 Host가 «Worker가 모르는 축»이라는 이유의 `NotExamined`로 채우고, Host가 모르는 축이 들면 `400`이다. `{axisKey, verdict, count, reason, evidence: [{command, excerpt}]}`. `verdict`는
    `Normal`·`Watch`·`Abnormal`·`NotExamined`. 판정에는 근거가, `NotExamined`에는 이유가 있어야 한다. `Watch`·`Abnormal`의
    `reason`은 그 판정이 리포의 일부만 읽고 나온 것임을 뜻한다 — `Normal`에는 `reason`을 붙일 수 없다.
  - `followUps[]`는 규칙마다 하나 — `{axisKey, ruleId, severity, grade, statement, locations: [{path, startLine, endLine, note}], locationCount}`.
    위치는 리포 안의 상대 경로로 1~20곳이고, 더 있으면 `locationCount`에 전체 수를 적는다. 최대 200건.
  - 규칙을 어기거나 검진이 읽는 커밋과 다르면 `400`, 본문이 1 MB를 넘으면 `413`, 요청이 `Running`이 아니거나 정적 품질 요청이 아니면 `409`, 성공하면 `201`.
  - `reason`이 있는 축이 하나라도 있으면 그 검사는 `Partial`, 모든 축이 `NotExamined`면 `NotRun`으로 끝난다.
- 분석이 실패하면 검사와 같은 `POST /inspection-requests/{id}/fail`로 보고한다.
- 실패 보고의 본문은 `{reason, toolCalls, cause}`이다. `cause`는 위 `failureCause`의 값 중 하나이고, 생략하면 `Unclassified`로 기록된다.
- 와이어 프로토콜 버전은 **7**이다. 프로토콜 4는 모델 제출에 `flows`·`invariants`·`outline`·`coverage`를 필수로
  더했다 — 그것을 보내지 않는 프로토콜 3 Worker는 분석을 다 마친 뒤 제출에서야 거부되므로, 이 Host는 프로토콜 4
  미만 Worker에게 일을 넘기지 않고 업데이트가 필요하다는 신호(`updateRequired: true`)만 돌려준다. (프로토콜 3은
  `claim-next` 응답에 요청 종류 `kind`를 더했었다.) 프로토콜 5는 `claim-next` 응답의 요청에 `language`(`en`·`ko`,
  분석 요청에서 생략되면 `null`)를 더했다 — Worker는 매뉴얼을 그 언어로 쓴다. 프로토콜 4 Worker는 언제나 영어로 쓰므로
  그때부터 프로토콜 5 미만 Worker에게는 일을 넘기지 않았다. 프로토콜 6은 `claim-next` 본문에 `repositories`·`origins`를, 응답의 요청에 `claim`을 더하고
  그 뒤의 호출에 `claim`을 요구한다 — 프로토콜 5 Worker는 첫 알림부터 거부된다. 프로토콜 7은 정적 품질 검사(`kind: "StaticQuality"`)를
  더했다 — 프로토콜 6 Worker는 그 요청을 읽지 못하므로 이 Host는 프로토콜 7 미만 Worker에게 일을 넘기지 않는다.

## 안정성 약속

Momos는 아직 0.x 단계이며, 공개 API의 하위 호환성을 아직 약속하지 않는다. 호환성보다 안정성·단순함을 우선한다(`CLAUDE.md`/`AGENTS.md`의 트레이드오프 서열 참고).
