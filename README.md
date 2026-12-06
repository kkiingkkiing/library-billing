# Library project

**English portfolio overview:** [Library and Billing Integration](docs/portfolio/README.md) — architecture, contribution boundaries, local demo and implementation guide.

Flask 도서관 웹사이트와 C# 연체료·청구 데모 프로젝트입니다.

> **코드 출처 및 재배포:** Flask 앱과 JSON API의 기반은 CISC 327 과제 제공 코드이며, 공개 재배포 허가를 받았습니다. 이 저장소가 별도의 오픈소스 라이선스를 부여하는 것은 아닙니다.

2026-11-25: 연결되지 않은 옛 관리자 화면·도서 추가·회원 선택·전체 날짜 변경 코드를 제거했습니다. 현재 회원 화면과 C# 청구 기능은 유지합니다. [삭제 범위와 정적 확인 결과](docs/production-readiness/관리자잔여코드삭제-2026-11-25.md).

## 폴더 안내

| 위치 | 내용 |
| --- | --- |
| `library-server/backend/` | Python Flask 코드, `routes/` API와 페이지 처리 |
| `library-server/frontend/templates/` | 도서관 화면 HTML |
| `library-server/frontend/static/` | 현재 화면 CSS |
| `billing-server/` | C# 청구 서비스와 검증 코드 |
| `library-server/tests/` | 도서관 API·회원·브라우저 테스트 |
| `billing-server/tests/Library.Billing.Checks/` | C# 연체료·청구·납부 검증 |
| `integration-tests/` | 두 서버를 함께 실행하는 연동 테스트 |
| `scripts/` | 실행·테스트 스크립트 본체 |
| `library-server/backend/data/` | 도서관 전용 DB |
| `billing-server/Library.Billing/data/` | 계산기 전용 DB |
| `docs/` | 고객요구사항, 구현할거, 오류해결리포트 및 screenshots |

각 서버의 단독 실행 스크립트는 `library-server/run.sh`와 `billing-server/run.sh`입니다. 루트에는 두 서버를 함께 실행하는 `demo.sh`와 공통 테스트가 있습니다. `.venv`와 `.tools`는 실행 환경이므로 이동하지 않습니다.

## 실행

프로젝트 루트에서, 기존 설치된 `.venv`와 `.tools`를 사용합니다.

```sh
sh demo.sh
```

- 도서관: http://127.0.0.1:5050/catalog
- 내 대출: http://127.0.0.1:5050/my-loans
- 연체료 계산기 사이트: http://127.0.0.1:5051/ (이 컴퓨터에서 로그인 없이 접속)
- C# 서비스: http://127.0.0.1:5051

5050·5051 포트가 비어 있어야 합니다. 이 명령은 `library-server/backend/data/library.db`와 `billing-server/Library.Billing/data/billing.db`를 계속 사용합니다. 연체료 계산기 화면과 결제는 로컬 데모용입니다.

`sh run.sh`는 Flask만 실행하고 `library-server/backend/data/library.db`를 사용합니다. `library-server/`에서 `flask --app app run`을 실행할 수 있으며 기본 DB는 `library-server/backend/data/library.db`입니다. `LIBRARY_DATABASE` 환경 변수로 DB 경로를 지정할 수 있습니다.

## Docker로 실행

프로젝트 루트에서 실행합니다. 두 이미지에는 로컬 DB와 인증 키가 포함되지 않습니다. 처음 체크아웃한 환경에서만 다음 명령으로 Compose용 키 파일을 생성하세요. 기존 파일은 덮어쓰지 않습니다.

```sh
(umask 077; set -C; echo "BILLING_SERVICE_TOKEN=$(openssl rand -hex 32)" > .env)
```

```sh
docker compose up --build -d --wait --wait-timeout 120
docker compose ps
```

도서관은 http://127.0.0.1:15050/catalog, 계산기는 http://127.0.0.1:15051/ 에서 엽니다. 기존 로컬 서버(5050·5051)와 함께 실행할 수 있습니다. 컨테이너끼리는 Compose 서비스 이름으로 HTTP 요청을 보냅니다. 각 DB는 별도의 Docker 볼륨에 보관되어 첫 실행에는 새 데이터로 시작합니다. 중지는 `docker compose down`이며 이 명령은 DB 볼륨을 보존합니다.

Docker 구성에는 내부 조회 전용 `library-reader`도 실행됩니다. 사용자 Flask가 C# 응답을 기다리는 동안 C#이 같은 Flask 스레드에 다시 요청하면 동시 요청에서 timeout이 발생하므로, C#의 `LibraryBaseUrl`은 `http://library-reader:5000/`을 사용합니다. reader는 같은 library-data 볼륨을 읽기 전용으로 열고 서비스 키가 필요한 세 가지 조회 API만 제공합니다. 외부 공개 포트, 로그인 세션, 스키마 초기화, 데이터 쓰기, C#으로의 재호출은 없습니다. 사용자 서버와 reader는 각각 1 worker/4 threads를 사용합니다.

이 분리는 Docker Compose 경로에 적용됩니다. `sh demo.sh` 등 호스트 단독 실행은 기존 두 프로세스 데모 구성입니다. DB를 다른 호스트로 분리하거나 SQLite WAL 모드로 바꿀 때는 공유 볼륨·잠금·읽기 전용 접근 조건을 다시 검증해야 합니다. reader가 먼저 시작하여 DB가 아직 없으면 503을 반환하며, DB를 임의 생성하지 않습니다.

세 Docker 서비스는 DB 조회를 포함하는 `/health`, `unless-stopped` 재시작 정책, 로그 회전(10 MiB×3)을 사용합니다. 메모리 한도는 library 256 MiB, reader 128 MiB, billing 512 MiB입니다. `docker compose ps`에서 health를 확인하거나 `python3 scripts/check_services.py`로 점검합니다. `--watch`를 붙이면 15초마다 확인하고 변경된 상태만 출력합니다. 외부 메시지 알림은 보내지 않습니다. unhealthy 표시만으로 Docker가 자동 재시작하지는 않으며 프로세스 종료와 구분해야 합니다.

요청의 `X-Request-ID`로 세 서버 로그를 연결할 수 있습니다. 서비스 키가 필요한 C# `/api/diagnostics/runtime`은 GC/힙/스레드 지표를 제공하며 공개 UI 프록시에는 노출하지 않습니다. 종속 API가 429를 반환하면 C#과 Flask는 429 및 제한된 Retry-After를 유지하며 자동 재시도하지 않습니다. 수정·검증·배포 기록은 `docs/production-readiness/배포오류수정.md`에 있습니다.

로컬 상시 감시·제한적 unhealthy 재시작·6시간 백업은 `scripts/operations_service.py`로 제공합니다. macOS에서는 `python3 scripts/install_operations_agent.py`로 사용자 LaunchAgent를 설치합니다. 실행/백업 데이터는 `~/Library/Application Support/project-lib-operations/`에 저장되며 매분 서비스·종속 호출·쓰기 권한·여유 공간을 확인합니다. 외부 발송은 없고 Mac 절전/로그아웃 동안은 실행되지 않습니다. [잔여 문제 대응·복원·배포 결과](docs/production-readiness/잔여문제대응-2026-11-25.md)를 참고하세요.

## 테스트

개발 의존성은 Python 3.12 기준입니다. 기존 가상환경을 덮어쓰지 않고 새 환경에서 실행하려면 다음과 같이 준비합니다.

```sh
python3.12 -m venv .tools/test-env
.tools/test-env/bin/pip install -r requirements-dev.txt
PLAYWRIGHT_BROWSERS_PATH="$PWD/.tools/browsers" .tools/test-env/bin/playwright install chromium
export PROJECT_LIB_TEST_PYTHON="$PWD/.tools/test-env/bin/python"
```

프로젝트 루트에서 필요한 범위만 실행할 수 있습니다. `sh test.sh`는 `PROJECT_LIB_TEST_PYTHON`을 사용하며 지정하지 않으면 기존 `.venv/bin/python`을 사용합니다. macOS 파일 감시 때문에 C# 테스트 시작이 멈추면 테스트 실행에만 `DOTNET_USE_POLLING_FILE_WATCHER=1`을 설정합니다.

```sh
sh test.sh -q library-server/tests
.tools/dotnet/dotnet run --project billing-server/tests/Library.Billing.Checks
sh test.sh -q integration-tests
```

C# 검증을 실행하면 통합 테스트에 필요한 Debug 서버도 빌드됩니다. 시스템에 설치한 SDK는 `.tools/dotnet/dotnet` 대신 `dotnet`을 사용합니다. Python 테스트 전체는 `sh test.sh -q`로 실행합니다.

## 로그인과 회원 데이터

`/register`에서 계정을 만들고 `/login`으로 로그인합니다. 도서 검색은 공개이며 대출·내 대출·청구는 로그인이 필요합니다. `My loans`에서 자신의 대출·반납·청구와 모의 납부를 확인할 수 있습니다.

회원 로그인 ID·비밀번호 해시·회원 번호는 도서관 SQLite의 `users`, 대출 상태는 기존 `borrow_records`, 청구·납부는 C#의 별도 SQLite DB에 저장합니다. 새 계정에는 기존 데모 대출을 연결하지 않습니다. 가입자는 항상 일반 회원입니다.

`sh demo.sh`는 Flask와 C#에 같은 서비스 인증 키를 설정합니다. C# API에 직접 브라우저로 접근하면 401이 반환되므로 Flask 웹사이트를 이용하세요. 로그인 상태는 도서관 DB의 `login_sessions`에 저장합니다. Flask 세션 서명 키 파일은 사용하지 않습니다. C# 서비스 인증 키만 DB 옆 숨김 파일에 유지합니다. 기존 임시 데모 DB를 재사용하려면 `LIBRARY_DEMO_DIR`를 지정하세요.

이메일 인증·비밀번호 재설정은 아직 없으며 인터넷 배포 전 HTTPS 및 Secure 쿠키 설정이 필요합니다.

로그인 ID: 이메일 대신 ID로 가입합니다(기존 DB의 `email` 열은 호환성을 위해 유지). 기본 비밀번호 최소 길이는 10자입니다. `LIBRARY_LOCAL_TEST_AUTH=1`을 명시한 서버의 루프백 접속에서만 `11` 같은 짧은 비밀번호로 가입·로그인할 수 있습니다. 이 명시적 로컬 테스트 모드는 비밀번호를 평문으로 저장하므로 실제 자격 증명에는 사용하지 않습니다. Docker Compose에서는 이 모드를 활성화하지 않습니다. 이메일 입력 HTML은 템플릿 주석으로 보관했습니다.


## 현재 데이터 위치 (2026-11-24 변경)

도서관은 `library-server/backend/data/library.db`, 계산기는 `billing-server/Library.Billing/data/billing.db`를 소유합니다. 별도 호스트에서 실행할 때는 양쪽에 같은 서비스 인증 키를 설정하고, 계산기의 `LibraryBaseUrl`과 도서관의 `BILLING_BASE_URL`을 상대 서버 주소로 지정합니다. 단독 계산기 실행 명령은 `sh billing-server/run.sh`입니다. 과거 로컬 데모 폴더를 명시하는 `LIBRARY_DEMO_DIR`은 호환용입니다.

로컬 데모 실행 후 로그인하고 [Billing demo](http://127.0.0.1:5050/billing-demo)를 엽니다. 일반 회원도 사용할 수 있습니다. Start sample loan → Due date 또는 3 days late → Return & finalize invoice 순서로 진행하고 연체 건은 Pay in full (demo)로 납부합니다. 테스트 회원이 카탈로그에서 한 권을 대출하며, 반납하면 재고가 복구됩니다. 날짜 버튼은 해당 샘플에만 적용됩니다.

## 사이트 연결 구조

회원 사이트(Flask, 5050)는 로그인·검색·대출·반납을, 연체료 계산기 사이트(ASP.NET Core, 5051)는 반납된 대출의 연체료 확인과 청구서 생성을 제공합니다. 두 사이트는 별도 프로세스와 세션을 사용합니다. 도서관만 library.db에 접근합니다. 계산기는 서비스 인증을 거쳐 도서관의 GET /api/billing/returned-loans에서 반납 목록을 받고, C#에서 연체료를 계산하고 청구서를 발행합니다. 연체료 계산기 사이트는 로컬 접속만 허용하며 Razor Pages antiforgery 토큰으로 폼 제출을 보호합니다.

두 사이트가 청구 기능을 호출하면 C# 서비스(5051)가 회원 사이트의 내부 API에서 반납 기한과 반납일을 조회하고 연체료를 계산합니다. 확정 청구와 모의 납부는 billing.db에 저장합니다. 연체료 계산기 사이트에서 반납 건을 선택하면 기존 청구서를 보여주거나 C#이 계산한 금액으로 청구서를 생성할 수 있습니다.

회계용 로컬 데모 API는 `GET /api/reports/monthly?month=2026-12`로 Toronto 달력 월별 청구·납부·기초·기말 잔액과 거래 상세를 통화별로 반환합니다. `GET /api/reports/invoices.xml`은 버전이 표시된 전체 청구 XML을 제공합니다. 두 API는 실제 회계 시스템 연동이 아니며, 감면·환불은 아직 보고서에 반영되지 않습니다.

일반 회원의 My loans에서 반납하면 반납일과 재고를 저장합니다. 연체료 계산기 사이트에서 해당 반납 건을 선택해 청구서를 발행합니다. 별도의 회원용 Billing demo는 기존 모의 시나리오를 제공합니다.
