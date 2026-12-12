Maple Key Overlay - OBS 플러그인 (실험 버전)

[설치]
1. OBS 를 완전히 종료합니다.
2. 이 압축 파일 안의 "maple-key-overlay" 폴더를 아래 위치에 그대로 넣습니다.
     %APPDATA%\obs-studio\plugins\
   (결과: %APPDATA%\obs-studio\plugins\maple-key-overlay\bin\64bit\maple-key-overlay.dll)
3. OBS 를 다시 켭니다.

[사용]
- 웹 브라우저로 http://127.0.0.1:8765/ 를 열면 제어판이 나옵니다. (OBS 가 켜져 있는 동안에만 열립니다)
- OBS 소스 + → 브라우저, 주소: http://127.0.0.1:8765/overlay
- 프리셋 만들기와 설정 방법은 exe 버전과 같습니다. 설정과 프리셋도 exe 버전과 같은 폴더(%APPDATA%\MapleKeyOverlay)를 씁니다.

[주의]
- exe 버전과 동시에 켜지 마세요. 같은 주소(포트 8765)를 쓰기 때문에 나중에 켠 쪽이 동작하지 않습니다.
- 게임이 관리자 권한으로 실행 중이면 OBS 도 관리자 권한으로 실행해야 키 입력이 들어옵니다. (Windows 권한 규칙)
- 프릭샷 같은 OBS 가 아닌 방송 프로그램에서는 쓸 수 없습니다. 그쪽은 exe 버전을 쓰세요.
- 자동 업데이트는 없습니다. 새 버전은 다운로드 페이지에서 받아 같은 위치에 덮어쓰세요.
- 동작이 이상하면 %APPDATA%\MapleKeyOverlay\plugin.log 를 확인하세요. (시작/오류 상태만 기록되며, 누른 키는 기록하지 않습니다.)

[제거]
- OBS 를 끄고 plugins 안의 maple-key-overlay 폴더를 삭제하면 끝입니다. 레지스트리에는 아무것도 등록하지 않습니다.
