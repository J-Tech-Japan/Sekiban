#!/usr/bin/env bash
# Full API exercise for the meeting-room templates: sekiban-dcb-decider and sekiban-dcb-decider-aws.
# usage: exercise-api.sh <API_BASE> [OUT_PREFIX] [MODE]
#   API_BASE   e.g. http://localhost:5141
#   OUT_PREFIX file prefix for results (default ./api); writes <prefix>.log, <prefix>.tsv, <prefix>.ids, <prefix>-sse-*.txt
#   MODE       full (default) | subset  (subset = create/enroll/read + rooms/quick reservation/approval)
# Exit code = number of failed expectations (0 on a correct app). Needs the sample users of Development
# (admin, user1 and user2; the IDs below are those in SampleUsers.cs).
# Uses `curl -q` (ignores ~/.curlrc) and retries 503 (Retry-After) itself.
B=${1:?api base}; P=${2:-./api}; MODE=${3:-full}
LOG=$P.log; TSV=$P.tsv; : > "$LOG"; : > "$TSV"
FAILS=0
ADID=0193f000-0000-7000-8000-000000000001
U1ID=0193f000-0000-7000-8000-000000000002
U2ID=$(uuidgen | tr 'A-Z' 'a-z')   # replaced by the user that this script registers
ACT=""      # ID of the acting user ("" = none)
u() { uuidgen | tr 'A-Z' 'a-z'; }
as() { case $1 in anon) ACT="";; user1) ACT=$U1ID;; user2) ACT=$U2ID;; admin) ACT=$ADID;; *) ACT=$1;; esac; }
# req METHOD PATH [BODY] -> sets CODE, BODY_OUT (retries 503 up to 15x)
req() {
  local m=$1 p=$2 d=${3:-} i out args=(-q -s -m 60 -w '\n%{http_code}' -X "$1")
  [[ -n "$ACT" ]] && args+=(-H "X-Acting-User: $ACT")
  [ -n "$d" ] && args+=(-H 'Content-Type: application/json' --data-binary "$d")
  for i in $(seq 1 15); do
    out=$(curl "${args[@]}" "$B$p")
    CODE=$(echo "$out" | tail -1); BODY_OUT=$(echo "$out" | sed '$d')
    [ "$CODE" = "503" ] && { echo "    (503 retry $i: $(echo "$BODY_OUT" | cut -c1-160))" >> "$LOG"; sleep 2; continue; }
    break
  done
}
# check NAME EXPECT_CODE_REGEX METHOD PATH [BODY] [BODY_GREP_REGEX]
check() {
  local name=$1 exp=$2 m=$3 p=$4 d=${5:-} g=${6:-} res=PASS
  req "$m" "$p" "$d"
  [[ "$CODE" =~ ^($exp)$ ]] || res=FAIL
  if [ -n "$g" ] && ! echo "$BODY_OUT" | grep -Eq -- "$g"; then res=FAIL; fi
  [ $res = FAIL ] && FAILS=$((FAILS+1))
  printf '%s\t%s\t%s %s\texpect=%s got=%s\t%s\n' "$res" "$name" "$m" "$p" "$exp" "$CODE" "$(echo "$BODY_OUT" | tr '\n' ' ' | cut -c1-220)" >> "$TSV"
  { echo ">>> [$res] $name : $m $p ${d:+body=$d} ${ACT:+(as $ACT)}"; echo "    HTTP $CODE expect=$exp ${g:+grep=$g}"; echo "    $(echo "$BODY_OUT" | cut -c1-900)"; } >> "$LOG"
}
# eventually NAME PATH GREP  — poll a GET until 200 and body matches (projection catch-up), max ~60s
eventually() {
  local name=$1 p=$2 g=$3 i
  for i in $(seq 1 30); do req GET "$p"; [ "$CODE" = 200 ] && echo "$BODY_OUT" | grep -Eq -- "$g" && break; sleep 2; done
  check "$name" 200 GET "$p" "" "$g"
}
note() { printf '%s\t%s\t\t\t%s\n' "$1" "$2" "$3" >> "$TSV"; [ "$1" = FAIL ] && FAILS=$((FAILS+1)); echo ">>> [$1] $2 $3" >> "$LOG"; }
jget() { echo "$BODY_OUT" | python3 -I -c "import sys,json
d=json.load(sys.stdin)
for k in sys.argv[1].split('.'):
  d=d[int(k)] if isinstance(d,list) else d.get(k)
print('' if d is None else d)" "$1" 2>/dev/null; }
sortable() { jget sortableUniqueId; }

SID=$(u); SID2=$(u); SID3=$(u); CID=$(u); CID2=$(u); NOSID=$(u); NOCID=$(u); FID=$(u); FID2=$(u); NOFID=$(u)
R1=$(u); R2=$(u); R3=$(u); NOR=$(u); TAG=$(date +%H%M%S)
# reservation slots: next month (allowed for non-admins: this month or next), day by run-minute to avoid clashes
NM=$(python3 -I -c "import datetime as d;t=d.date.today().replace(day=1);n=(t+d.timedelta(days=32)).replace(day=1);print(n.strftime('%Y-%m'))")
FAR=$(python3 -I -c "import datetime as d;t=d.date.today().replace(day=1);print((t+d.timedelta(days=100)).replace(day=1).strftime('%Y-%m'))")
slot() { echo "\"startTime\":\"$NM-$1T$2:00:00Z\",\"endTime\":\"$NM-$1T$3:00:00Z\""; }
echo "SID=$SID SID2=$SID2 SID3=$SID3 CID=$CID CID2=$CID2 FID=$FID R1=$R1 R2=$R2" > "$P.ids"

# ---------- infra ----------
as anon
check "health" 200 GET /health "" Healthy
check "alive" 200 GET /alive "" Healthy
check "openapi" 200 GET /openapi/v1.json "" '"/api/reservations/quick"'
check "scalar UI" 200 GET /scalar/v1

# ---------- users and the acting user ----------
eventually "sample users are registered" /api/users "$ADID"
check "user directory lists the administrator" 200 GET /api/users "" "$ADID\"[^}]*\"isAdmin\":true"
check "user directory lists user1 (not an administrator)" 200 GET /api/users "" "$U1ID\"[^}]*\"isAdmin\":false"
NEWMAIL="fullpass-$TAG-$RANDOM@example.com"
check "register a user (no acting user needed)" 200 POST /api/users "{\"displayName\":\"Fullpass User\",\"email\":\"$NEWMAIL\",\"department\":\"QA\"}" '"success":true'
U2ID=$(jget userId); U2_SORT=$(sortable)
echo "U1ID=$U1ID ADID=$ADID U2ID=$U2ID" >> "$P.ids"
check "the list waits for the registered user" 200 GET "/api/users?waitForSortableUniqueId=$U2_SORT" "" "$U2ID\"[^}]*$NEWMAIL"
check "FAIL register without a name" 400 POST /api/users "{\"displayName\":\"\",\"email\":\"$NEWMAIL\"}"
check "FAIL register with an invalid e-mail address" 400 POST /api/users '{"displayName":"X","email":"not-an-email"}'
check "FAIL register malformed body" 400 POST /api/users '{"email":'
check "reading needs no acting user" 200 GET /api/rooms
ROOM_X="{\"roomId\":\"$(u)\",\"name\":\"X\",\"capacity\":4,\"location\":\"F1\",\"equipment\":[]}"
check "FAIL a command without an acting user" 400 POST /api/rooms "$ROOM_X" "X-Acting-User"
as "$(u)"; check "FAIL a command with an unknown acting user" 400 POST /api/rooms "$ROOM_X" "not registered"
as nobody; check "FAIL a command with a malformed acting user" 400 POST /api/rooms "$ROOM_X" "X-Acting-User"
as user1; check "FAIL user1 changes a monthly limit" 403 POST /api/users/$U1ID/monthly-limit '{"monthlyReservationLimit":1000}'
as admin; check "admin raises user1 monthly limit to 1000 (script makes many reservations)" 200 POST /api/users/$U1ID/monthly-limit '{"monthlyReservationLimit":1000}' '"success":true'

# ---------- students / classrooms ----------
as anon
check "create student A (max 1)" 200 POST /api/students "{\"studentId\":\"$SID\",\"name\":\"Alice Fullpass\",\"maxClassCount\":1}" sortableUniqueId
check "create student B (max 3)" 200 POST /api/students "{\"studentId\":\"$SID2\",\"name\":\"Bob Fullpass\",\"maxClassCount\":3}"
check "create student C (max 3)" 200 POST /api/students "{\"studentId\":\"$SID3\",\"name\":\"Carol Fullpass\",\"maxClassCount\":3}"
check "create classroom Math (10)" 200 POST /api/classrooms "{\"classRoomId\":\"$CID\",\"name\":\"Math 101 Fullpass\",\"maxStudents\":10}" sortableUniqueId
check "create classroom Art (1)" 200 POST /api/classrooms "{\"classRoomId\":\"$CID2\",\"name\":\"Art 101 Fullpass\",\"maxStudents\":1}"
check "get student A" 200 GET /api/students/$SID "" "Alice Fullpass"
check "get classroom Math" 200 GET /api/classrooms/$CID "" "Math 101 Fullpass"
check "enroll A->Math" 200 POST /api/enrollments/add "{\"studentId\":\"$SID\",\"classRoomId\":\"$CID\"}" "enrolled"
ENR_SORT=$(sortable)
check "enroll B->Art (fills Art)" 200 POST /api/enrollments/add "{\"studentId\":\"$SID2\",\"classRoomId\":\"$CID2\"}"
check "enroll B->Math" 200 POST /api/enrollments/add "{\"studentId\":\"$SID2\",\"classRoomId\":\"$CID\"}"
check "student A shows enrollment" 200 GET /api/students/$SID "" "$CID"
check "classroom Math shows A" 200 GET /api/classrooms/$CID "" "$SID"

if [ "$MODE" = full ]; then
check "FAIL dup student" 400 POST /api/students "{\"studentId\":\"$SID\",\"name\":\"Alice Again\",\"maxClassCount\":1}" "Already Exists"
check "FAIL student maxClassCount=0 (Range 1..10)" 400 POST /api/students "{\"studentId\":\"$(u)\",\"name\":\"Zero\",\"maxClassCount\":0}"
check "FAIL student empty name" 400 POST /api/students "{\"studentId\":\"$(u)\",\"name\":\"\",\"maxClassCount\":2}"
check "FAIL student malformed json" 400 POST /api/students '{"studentId":'
check "FAIL student wrong type" 400 POST /api/students '{"studentId":"not-a-guid","name":"x","maxClassCount":1}'
check "FAIL dup classroom" 400 POST /api/classrooms "{\"classRoomId\":\"$CID\",\"name\":\"Math again\",\"maxStudents\":10}" "Already Exists"
check "FAIL classroom maxStudents=0" 400 POST /api/classrooms "{\"classRoomId\":\"$(u)\",\"name\":\"Zero room\",\"maxStudents\":0}" error
check "FAIL classroom empty name" 400 POST /api/classrooms "{\"classRoomId\":\"$(u)\",\"name\":\"\",\"maxStudents\":5}" error
check "FAIL enroll twice" 400 POST /api/enrollments/add "{\"studentId\":\"$SID\",\"classRoomId\":\"$CID\"}"
check "FAIL enroll over student max (A max 1)" 400 POST /api/enrollments/add "{\"studentId\":\"$SID\",\"classRoomId\":\"$CID2\"}"
check "FAIL enroll into full classroom (Art)" 400 POST /api/enrollments/add "{\"studentId\":\"$SID3\",\"classRoomId\":\"$CID2\"}"
check "FAIL enroll missing student" 400 POST /api/enrollments/add "{\"studentId\":\"$NOSID\",\"classRoomId\":\"$CID\"}"
check "FAIL enroll missing classroom" 400 POST /api/enrollments/add "{\"studentId\":\"$SID3\",\"classRoomId\":\"$NOCID\"}"
check "FAIL drop not enrolled" 400 POST /api/enrollments/drop "{\"studentId\":\"$SID3\",\"classRoomId\":\"$CID\"}"
check "FAIL drop missing student" 400 POST /api/enrollments/drop "{\"studentId\":\"$NOSID\",\"classRoomId\":\"$CID\"}"
check "FAIL enroll malformed json" 400 POST /api/enrollments/add '{"studentId":1}'
check "404 missing student" 404 GET /api/students/$NOSID
check "404 missing classroom" 404 GET /api/classrooms/$NOCID
check "404 non-guid student id (route constraint)" 404 GET /api/students/not-a-guid
check "drop B from Math" 200 POST /api/enrollments/drop "{\"studentId\":\"$SID2\",\"classRoomId\":\"$CID\"}" dropped
check "drop B from Art (frees Art)" 200 POST /api/enrollments/drop "{\"studentId\":\"$SID2\",\"classRoomId\":\"$CID2\"}" dropped
check "enroll C->Art after it freed up" 200 POST /api/enrollments/add "{\"studentId\":\"$SID3\",\"classRoomId\":\"$CID2\"}"
fi

eventually "list students contains A" "/api/students?pageSize=200&waitForSortableUniqueId=$ENR_SORT" "$SID"
eventually "list classrooms contains Math" "/api/classrooms?pageSize=200" "$CID"
if [ "$MODE" = full ]; then
check "list students page 2 size 1" 200 GET "/api/students?pageNumber=2&pageSize=1"
check "FAIL list students pageSize=0" 400 GET "/api/students?pageSize=0" "" pageSize
check "FAIL list students pageNumber=-1" 400 GET "/api/students?pageNumber=-1" "" pageNumber
check "FAIL list students bad pageSize type" 400 GET "/api/students?pageSize=abc"
check "FAIL list students garbage waitForSortableUniqueId" 400 GET "/api/students?waitForSortableUniqueId=garbage" "" waitForSortableUniqueId
check "list classrooms wait for a future sortable id" "200|408|504" GET "/api/classrooms?waitForSortableUniqueId=999999999999999999999999999999"
fi

# ---------- enrollment list and view status ----------
eventually "enrollments filter by student A" "/api/enrollments?studentId=$SID&waitForSortableUniqueId=$ENR_SORT" "$CID"
check "enrollments filter by classroom Math" 200 GET "/api/enrollments?classRoomId=$CID" "" "$SID\"[^}]*\"studentName\":\"Alice Fullpass\""
check "enrollments all" 200 GET /api/enrollments "" "$SID"
check "status of the views" 200 GET /api/views/status
if [ "$MODE" = full ]; then
check "enrollments page 2 size 1" 200 GET "/api/enrollments?pageNumber=2&pageSize=1"
check "enrollments bad guid filter" 400 GET "/api/enrollments?studentId=nope"
check "students future sortable id (504 after wait)" 504 GET "/api/students?waitForSortableUniqueId=999999999999999999999999999999"
eventually "enrollments for C in Art (after drop/re-enroll)" "/api/enrollments?classRoomId=$CID2" "$SID3"
fi

# ---------- weather ----------
check "create forecast Tokyo" 200 POST /api/inputweatherforecast "{\"forecastId\":\"$FID\",\"location\":\"Tokyo\",\"date\":\"2026-11-20\",\"temperatureC\":18,\"summary\":\"Mild\"}" '"success":true'
check "create forecast Osaka (no id, temp 35)" 200 POST /api/inputweatherforecast "{\"location\":\"Osaka\",\"date\":\"2026-11-21\",\"temperatureC\":35,\"summary\":\"Hot\"}" '"success":true'
FID2=$(jget aggregateId); echo "FID2(server)=$FID2" >> "$P.ids"
check "change location Tokyo->Kyoto" 200 POST /api/updateweatherforecastlocation "{\"forecastId\":\"$FID\",\"newLocationName\":\"Kyoto\"}" '"success":true'
W_SORT=$(sortable)
eventually "weatherforecast list shows Kyoto" "/api/weatherforecast?waitForSortableUniqueId=$W_SORT" "Kyoto"
eventually "weatherforecast/single list shows Kyoto" "/api/weatherforecast/single?waitForSortableUniqueId=$W_SORT" "Kyoto"
check "weatherforecast count" 200 GET "/api/weatherforecast/count?waitForSortableUniqueId=$W_SORT" "" totalCount
check "weatherforecast/single count" 200 GET "/api/weatherforecast/single/count"
eventually "UWMV shows Kyoto" "/api/weatherforecast-uwmv" "Kyoto"
check "UWMV diagnostics" 200 GET /api/weatherforecast-uwmv/diagnostics "" safeCount
if [ "$MODE" = full ]; then
check "FAIL forecast temp 99 out of Range(-50,50)" 400 POST /api/inputweatherforecast "{\"location\":\"Osaka\",\"date\":\"2026-11-21\",\"temperatureC\":99,\"summary\":\"Hot\"}"
check "FAIL dup forecast id" 400 POST /api/inputweatherforecast "{\"forecastId\":\"$FID\",\"location\":\"Tokyo\",\"date\":\"2026-11-20\",\"temperatureC\":18}" "already exists"
check "FAIL forecast empty location" 400 POST /api/inputweatherforecast "{\"location\":\"\",\"date\":\"2026-11-20\",\"temperatureC\":18}"
check "FAIL forecast summary >200" 400 POST /api/inputweatherforecast "{\"location\":\"X\",\"date\":\"2026-11-20\",\"temperatureC\":18,\"summary\":\"$(printf 'a%.0s' $(seq 1 210))\"}"
check "FAIL forecast bad date" 400 POST /api/inputweatherforecast "{\"location\":\"X\",\"date\":\"2026-13-45\",\"temperatureC\":18}"
check "FAIL forecast temperature as string" 400 POST /api/inputweatherforecast "{\"location\":\"X\",\"date\":\"2026-11-20\",\"temperatureC\":\"hot\"}"
check "change location to same name" 200 POST /api/updateweatherforecastlocation "{\"forecastId\":\"$FID\",\"newLocationName\":\"Kyoto\"}"
check "FAIL change location missing forecast" 400 POST /api/updateweatherforecastlocation "{\"forecastId\":\"$NOFID\",\"newLocationName\":\"Nowhere\"}" "does not exist"
check "FAIL change location empty name" 400 POST /api/updateweatherforecastlocation "{\"forecastId\":\"$FID\",\"newLocationName\":\"\"}"
check "remove forecast Osaka" 200 POST /api/removeweatherforecast "{\"forecastId\":\"$FID2\"}" '"success":true'
W_SORT=$(sortable)
check "FAIL remove Osaka again" 400 POST /api/removeweatherforecast "{\"forecastId\":\"$FID2\"}"
check "FAIL change location of deleted" 400 POST /api/updateweatherforecastlocation "{\"forecastId\":\"$FID2\",\"newLocationName\":\"Kobe\"}"
check "FAIL remove missing" 400 POST /api/removeweatherforecast "{\"forecastId\":\"$NOFID\"}" "does not exist"
check "weatherforecast list excludes deleted Osaka" 200 GET "/api/weatherforecast?pageSize=500&waitForSortableUniqueId=$W_SORT"
echo "$BODY_OUT" | grep -q "$FID2" && note FAIL "deleted forecast still listed"
eventually "UWMV includeDeleted shows Osaka tombstone" "/api/weatherforecast-uwmv?includeDeleted=true" "$FID2\"[^}]*\"isDeleted\":true"
check "UWMV live view hides Osaka" 200 GET "/api/weatherforecast-uwmv"
echo "$BODY_OUT" | grep -q "$FID2" && note FAIL "UWMV live view still shows deleted"
check "weatherforecast pageSize=1 page=2" 200 GET "/api/weatherforecast?pageNumber=2&pageSize=1"
for x in weatherforecast weatherforecast/single; do
  check "$x event-statistics" 200 GET /api/$x/event-statistics
  check "$x status" 200 GET /api/$x/status
done
fi

# ---------- meeting rooms ----------
as admin
check "admin create room R1 (no approval, Projector/Whiteboard)" 200 POST /api/rooms "{\"roomId\":\"$R1\",\"name\":\"Fullpass Room A $TAG\",\"capacity\":8,\"location\":\"Floor 3\",\"equipment\":[\"Projector\",\"Whiteboard\"],\"requiresApproval\":false}" '"success":true'
check "admin create room R2 (requires approval)" 200 POST /api/rooms "{\"roomId\":\"$R2\",\"name\":\"Fullpass Board Room $TAG\",\"capacity\":20,\"location\":\"Floor 10\",\"equipment\":[\"Video Conference\"],\"requiresApproval\":true}" '"success":true'
as user1
check "FAIL non-admin creates a room (administrators only)" 403 POST /api/rooms "{\"roomId\":\"$R3\",\"name\":\"User-made Room $TAG\",\"capacity\":4,\"location\":\"Floor 1\",\"equipment\":[],\"requiresApproval\":false}"
check "FAIL non-admin updates a room (administrators only)" 403 PUT /api/rooms/$R1 "{\"name\":\"Hijacked $TAG\",\"capacity\":1,\"location\":\"Floor 3\",\"equipment\":[]}"
as admin
check "update room R1 (capacity 10, add TV)" 200 PUT /api/rooms/$R1 "{\"name\":\"Fullpass Room A $TAG\",\"capacity\":10,\"location\":\"Floor 3\",\"equipment\":[\"Projector\",\"Whiteboard\",\"TV\"]}" '"success":true'
ROOM_SORT=$(sortable)
eventually "room list shows R1 updated (capacity 10)" "/api/rooms?waitForSortableUniqueId=$ROOM_SORT" "$R1\"[^}]*\"capacity\":10"
if [ "$MODE" = full ]; then
check "FAIL room empty name" 400 POST /api/rooms "{\"roomId\":\"$(u)\",\"name\":\"\",\"capacity\":5,\"location\":\"F1\",\"equipment\":[]}"
check "FAIL room capacity 0" 400 POST /api/rooms "{\"roomId\":\"$(u)\",\"name\":\"Zero cap\",\"capacity\":0,\"location\":\"F1\",\"equipment\":[]}"
check "FAIL duplicate room id" 400 POST /api/rooms "{\"roomId\":\"$R1\",\"name\":\"Dup\",\"capacity\":5,\"location\":\"F1\",\"equipment\":[]}" "already exists"
check "FAIL update missing room" "400|404" PUT /api/rooms/$NOR "{\"name\":\"Nope\",\"capacity\":5,\"location\":\"F1\",\"equipment\":[]}"
check "FAIL rooms bad guid route" 404 PUT /api/rooms/not-a-guid "{\"name\":\"Nope\",\"capacity\":5,\"location\":\"F1\",\"equipment\":[]}"
fi

# ---------- SSE: subscribe before the reservation commands ----------
curl -q -s -N -m 900 "$B/api/stream/reservations" > "$P-sse-reservations.txt" 2>&1 &
SSE1=$!
curl -q -s -N -m 900 "$B/api/stream/approvals" > "$P-sse-approvals.txt" 2>&1 &
SSE2=$!
sleep 2

# ---------- reservations: individual commands ----------
as user1
check "draft D1 in R1 (Projector)" 200 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 02 10 11),\"purpose\":\"Fullpass draft D1\",\"selectedEquipment\":[\"projector\"]}" '"success":true'
D1=$(jget reservationId)
check "hold D1" 200 POST /api/reservations/$D1/hold "{\"roomId\":\"$R1\",\"requiresApproval\":false}" '"success":true'
check "FAIL confirm D1 as user1 (administrators only)" 403 POST /api/reservations/$D1/confirm "{\"roomId\":\"$R1\"}"
as admin
check "confirm D1 as admin" 200 POST /api/reservations/$D1/confirm "{\"roomId\":\"$R1\"}" '"success":true'
D1_SORT=$(sortable)
eventually "reservation list shows D1 Confirmed" "/api/reservations?waitForSortableUniqueId=$D1_SORT" "$D1\"[^}]*\"status\":\"Confirmed\""
check "by-room R1 shows D1 with Projector" 200 GET "/api/reservations/by-room/$R1" "" "$D1\"[^}]*\"selectedEquipment\":\\[\"Projector\"\\]"
as user1
check "quick reservation in R1 (no approval)" 200 POST /api/reservations/quick "{\"roomId\":\"$R1\",$(slot 03 09 10),\"purpose\":\"Fullpass quick Q1\",\"selectedEquipment\":[\"Whiteboard\"]}" '"requiresApproval":false'
Q1=$(jget reservationId)
check "FAIL quick conflicting with D1" 400 POST /api/reservations/quick "{\"roomId\":\"$R1\",\"startTime\":\"$NM-02T10:30:00Z\",\"endTime\":\"$NM-02T11:30:00Z\",\"purpose\":\"conflict\"}" "conflict"
check "draft D2 overlapping D1" 200 POST /api/reservations/draft "{\"roomId\":\"$R1\",\"startTime\":\"$NM-02T10:30:00Z\",\"endTime\":\"$NM-02T11:30:00Z\",\"purpose\":\"Fullpass D2 overlap\"}"
D2=$(jget reservationId)
check "FAIL hold D2 conflicts with confirmed D1" 400 POST /api/reservations/$D2/hold "{\"roomId\":\"$R1\",\"requiresApproval\":false}" "conflict"
check "cancel D1 (organizer)" 200 POST /api/reservations/$D1/cancel "{\"roomId\":\"$R1\",\"reason\":\"Fullpass cancel\"}" '"success":true'
check "hold D2 after D1 cancelled (slot freed)" 200 POST /api/reservations/$D2/hold "{\"roomId\":\"$R1\",\"requiresApproval\":false}" '"success":true'
check "cancel D2 (held)" 200 POST /api/reservations/$D2/cancel "{\"roomId\":\"$R1\",\"reason\":\"cleanup\"}"
if [ "$MODE" = full ]; then
check "FAIL cancel D1 again" 400 POST /api/reservations/$D1/cancel "{\"roomId\":\"$R1\",\"reason\":\"again\"}" "cannot be cancelled"
check "FAIL hold D1 (cancelled, not draft)" 400 POST /api/reservations/$D1/hold "{\"roomId\":\"$R1\",\"requiresApproval\":false}" "not in draft"
as admin; check "FAIL confirm cancelled D1" 400 POST /api/reservations/$D1/confirm "{\"roomId\":\"$R1\"}" "invalid state"
as user1
check "FAIL draft equipment not in room" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 04 10 11),\"purpose\":\"bad equipment\",\"selectedEquipment\":[\"Hologram\"]}" "not available"
check "FAIL draft end before start" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 04 11 10),\"purpose\":\"backwards\"}" "End time"
check "FAIL draft in the past" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",\"startTime\":\"2020-01-01T10:00:00Z\",\"endTime\":\"2020-01-01T11:00:00Z\",\"purpose\":\"past\"}" "past"
check "FAIL draft missing room" 400 POST /api/reservations/draft "{\"roomId\":\"$NOR\",$(slot 04 10 11),\"purpose\":\"no room\"}" "not found"
check "FAIL draft too far ahead (non-admin, $FAR)" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",\"startTime\":\"$FAR-05T10:00:00Z\",\"endTime\":\"$FAR-05T11:00:00Z\",\"purpose\":\"far\"}" "this month or next"
check "FAIL draft empty purpose" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 04 10 11),\"purpose\":\"\"}"
check "FAIL draft purpose > 500" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 04 10 11),\"purpose\":\"$(printf 'p%.0s' $(seq 1 510))\"}"
check "FAIL hold unknown reservation" 400 POST /api/reservations/"$(u)"/hold "{\"roomId\":\"$R1\",\"requiresApproval\":false}" "not found"
check "FAIL cancel unknown reservation" 400 POST /api/reservations/"$(u)"/cancel "{\"roomId\":\"$R1\",\"reason\":\"x\"}" "not found"
check "FAIL cancel without reason" 400 POST /api/reservations/$Q1/cancel "{\"roomId\":\"$R1\"}"
check "FAIL quick missing room" 400 POST /api/reservations/quick "{\"roomId\":\"$NOR\",$(slot 05 10 11),\"purpose\":\"x\"}" "not found"
check "FAIL quick end before start" 400 POST /api/reservations/quick "{\"roomId\":\"$R1\",$(slot 05 11 10),\"purpose\":\"x\"}"
check "FAIL draft bad json" 400 POST /api/reservations/draft '{"roomId":'
as anon; check "FAIL draft without an acting user" 400 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 04 10 11),\"purpose\":\"nobody\"}" "X-Acting-User"
# --- guards: room and approval checks on hold, organizer / admin checks on cancel and reject ---
as user1
check "draft D3 in R1 for the hold-room check" 200 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 06 10 11),\"purpose\":\"Fullpass D3 room check\"}"
D3=$(jget reservationId)
check "FAIL hold D3 with a roomId that does not exist" 400 POST /api/reservations/$D3/hold "{\"roomId\":\"$NOR\",\"requiresApproval\":false}"
check "draft D4b in approval room R2" 200 POST /api/reservations/draft "{\"roomId\":\"$R2\",$(slot 07 13 14),\"purpose\":\"Fullpass D4b approval check\"}"
D4B=$(jget reservationId)
check "FAIL hold D4b with a self-chosen approvalRequestId that has no approval flow" 400 POST /api/reservations/$D4B/hold "{\"roomId\":\"$R2\",\"requiresApproval\":true,\"approvalRequestId\":\"$(u)\"}" "not found"
check "draft D4 in approval room R2" 200 POST /api/reservations/draft "{\"roomId\":\"$R2\",$(slot 07 10 11),\"purpose\":\"Fullpass D4 approval hold\"}"
D4=$(jget reservationId)
# Holding a draft in an approval room without an approvalRequestId starts the approval flow itself.
check "hold D4 without approvalRequestId starts the approval flow" 200 POST /api/reservations/$D4/hold "{\"roomId\":\"$R2\",\"requiresApproval\":true}" '"success":true'
D4_SORT=$(sortable)
check "draft D5 for the reject checks" 200 POST /api/reservations/draft "{\"roomId\":\"$R1\",$(slot 08 10 11),\"purpose\":\"Fullpass D5 reject check\"}"
D5=$(jget reservationId)
as user2
check "FAIL other user cancels user1's reservation Q1" 403 POST /api/reservations/$Q1/cancel "{\"roomId\":\"$R1\",\"reason\":\"not mine\"}"
check "FAIL non-admin rejects user1's draft D5" 403 POST /api/reservations/$D5/reject "{\"roomId\":\"$R1\",\"approvalRequestId\":\"$(u)\",\"reason\":\"not admin\"}"
as admin
eventually "approval inbox has the request started by holding D4" "/api/approvals?waitForSortableUniqueId=$D4_SORT" "$D4"
check "FAIL reject an already-cancelled reservation D1" 400 POST /api/reservations/$D1/reject "{\"roomId\":\"$R1\",\"approvalRequestId\":\"$(u)\",\"reason\":\"late\"}"
check "FAIL reject unknown reservation" 400 POST /api/reservations/"$(u)"/reject "{\"roomId\":\"$R1\",\"approvalRequestId\":\"$(u)\",\"reason\":\"x\"}" "not found"
fi

# ---------- approval flow ----------
as user1
check "quick reservation in approval room R2 (A1)" 200 POST /api/reservations/quick "{\"roomId\":\"$R2\",$(slot 10 13 14),\"purpose\":\"Fullpass board meeting A1\",\"approvalRequestComment\":\"please approve A1\"}" '"requiresApproval":true'
A1=$(jget reservationId); AR1=$(jget approvalRequestId)
check "quick reservation in approval room R2 (A2, will be rejected)" 200 POST /api/reservations/quick "{\"roomId\":\"$R2\",$(slot 11 13 14),\"purpose\":\"Fullpass board meeting A2\"}" '"requiresApproval":true'
A2=$(jget reservationId); AR2=$(jget approvalRequestId)
A2_SORT=$(sortable)
echo "R1=$R1 R2=$R2 D1=$D1 Q1=$Q1 A1=$A1 AR1=$AR1 A2=$A2 AR2=$AR2" >> "$P.ids"
as admin
eventually "approval inbox (pending) has A1 with room name" "/api/approvals?waitForSortableUniqueId=$A2_SORT" "$AR1\"[^}]*\"roomName\":\"Fullpass Board Room"
check "approval inbox has A2" 200 GET "/api/approvals" "" "$AR2"
check "approve A1" 200 POST /api/approvals/$AR1/decision "{\"decision\":\"Approved\",\"comment\":\"ok by fullpass\"}" '"decision":"Approved"'
check "reject A2 via decision" 200 POST /api/approvals/$AR2/decision "{\"decision\":\"Rejected\",\"comment\":\"no by fullpass\"}" '"decision":"Rejected"'
AP_SORT=$(jget reservationSortableUniqueId)
eventually "A1 Confirmed after approval" "/api/reservations/by-room/$R2?waitForSortableUniqueId=$AP_SORT" "$A1\"[^}]*\"status\":\"Confirmed\""
check "A2 Rejected after decision" 200 GET "/api/reservations/by-room/$R2" "" "$A2\"[^}]*\"status\":\"Rejected\""
check "approval inbox pendingOnly=false shows decided" 200 GET "/api/approvals?pendingOnly=false" "" "$AR1"
if [ "$MODE" = full ]; then
check "FAIL decide A1 again (not pending)" 400 POST /api/approvals/$AR1/decision "{\"decision\":\"Rejected\",\"comment\":\"again\"}" "not pending"
check "FAIL decide unknown approval" 400 POST /api/approvals/"$(u)"/decision "{\"decision\":\"Approved\"}"
check "FAIL decision invalid enum value" 400 POST /api/approvals/$AR1/decision "{\"decision\":\"Maybe\"}"
as user1; check "FAIL decision as user1 (administrators only)" 403 POST /api/approvals/$AR1/decision "{\"decision\":\"Approved\"}"
check "FAIL confirm A2 (rejected) as user1 still 403" 403 POST /api/reservations/$A2/confirm "{\"roomId\":\"$R2\"}"
fi

# ---------- users (admin) / monthly limit ----------
as admin
check "user directory activeOnly" 200 GET "/api/users?activeOnly=true" "" "admin@example.com"
U2DIR=$U2ID
check "set new user monthly limit 1" 200 POST /api/users/$U2DIR/monthly-limit '{"monthlyReservationLimit":1}' '"monthlyReservationLimit":1'
if [ "$MODE" = full ]; then
check "FAIL monthly limit 0" 400 POST /api/users/$U2DIR/monthly-limit '{"monthlyReservationLimit":0}'
check "FAIL monthly limit 1001 (Range 1..1000)" 400 POST /api/users/$U2DIR/monthly-limit '{"monthlyReservationLimit":1001}'
check "FAIL monthly limit unknown user" 400 POST /api/users/"$(u)"/monthly-limit '{"monthlyReservationLimit":3}' "not registered"
as user2
check "new user quick #1 within limit" 200 POST /api/reservations/quick "{\"roomId\":\"$R1\",$(slot 12 15 16),\"purpose\":\"user2 within limit\"}"
check "FAIL new user quick #2 exceeds monthly limit 1" 400 POST /api/reservations/quick "{\"roomId\":\"$R1\",$(slot 13 15 16),\"purpose\":\"user2 over limit\"}" "limit exceeded"
as admin
check "admin may reserve beyond next month" 200 POST /api/reservations/quick "{\"roomId\":\"$R1\",\"startTime\":\"$FAR-05T10:00:00Z\",\"endTime\":\"$FAR-05T11:00:00Z\",\"purpose\":\"admin far ahead\"}"
check "set new user monthly limit back to 10" 200 POST /api/users/$U2DIR/monthly-limit '{"monthlyReservationLimit":10}'
fi

# ---------- SSE results ----------
sleep 3; kill $SSE1 $SSE2 2>/dev/null; wait $SSE1 $SSE2 2>/dev/null
n1=$(grep -c '^data:' "$P-sse-reservations.txt"); n2=$(grep -c '^data:' "$P-sse-approvals.txt")
[[ "$n1" -gt 0 ]] && note PASS "SSE /api/stream/reservations received $n1 events" "$(grep -m1 '^data:' "$P-sse-reservations.txt" | cut -c1-200)" || note FAIL "SSE /api/stream/reservations received no events" "$(head -c 300 "$P-sse-reservations.txt")"
[[ "$n2" -gt 0 ]] && note PASS "SSE /api/stream/approvals received $n2 events" "$(grep -m1 '^data:' "$P-sse-approvals.txt" | cut -c1-200)" || note FAIL "SSE /api/stream/approvals received no events" "$(head -c 300 "$P-sse-approvals.txt")"

# ---------- test data (Development only, admin only) ----------
as anon; check "FAIL test-data without an acting user" 400 POST /api/test-data/generate-rooms
as user1
check "FAIL test-data generate-rooms as non-admin" 403 POST /api/test-data/generate-rooms
check "FAIL test-data generate-reservations as non-admin" 403 POST "/api/test-data/generate-reservations?roomId=$R1&timeZoneOffsetMinutes=-540"
check "FAIL test-data generate as non-admin" 403 POST "/api/test-data/generate?timeZoneOffsetMinutes=-540"
as admin
check "test-data generate-rooms (admin)" 200 POST /api/test-data/generate-rooms "" roomsCreated
TR=$(echo "$BODY_OUT" | python3 -I -c "import sys,json;print((json.load(sys.stdin).get('roomIds') or [''])[0])" 2>/dev/null)
check "test-data generate-reservations?roomId (admin)" 200 POST "/api/test-data/generate-reservations?roomId=$TR&timeZoneOffsetMinutes=-540"
if [ "$MODE" = full ]; then
check "test-data generate (user+rooms+reservations, admin)" 200 POST "/api/test-data/generate?timeZoneOffsetMinutes=-540" "" roomsCreated
echo "    test-data generate errors: $(jget errors | cut -c1-400)" >> "$LOG"
fi

# ---------- projection maintenance (Development only) ----------
NAMES="WeatherForecastProjection WeatherForecastProjectorWithTagStateProjector"
as anon
for n in $NAMES; do
  check "status $n" 200 GET "/api/projections/status?name=$n"
  for field in fallbackChecks fallbackRefreshes lastFallbackCheckTime fallbackAppliedEvents eventsSkippedBeforeSafeHead; do
    [[ "$BODY_OUT" == *\"$field\":* ]] || note FAIL "status $n" "missing $field"
  done
  check "persist $n" 200 POST "/api/projections/persist?name=$n" "" success
  [ "$MODE" = full ] || continue
  check "snapshot(unsafe) $n" 200 GET "/api/projections/snapshot?name=$n"
  check "snapshot(safe) $n" 200 GET "/api/projections/snapshot?name=$n&unsafeState=false"
  check "refresh $n" 200 POST "/api/projections/refresh?name=$n" "" success
done
if [ "$MODE" = full ]; then
check "overwrite-version WeatherForecastProjection" "200|400" POST "/api/projections/overwrite-version?name=WeatherForecastProjection&newVersion=fullpass-v2"
check "deactivate WeatherForecastProjection" 200 POST "/api/projections/deactivate?name=WeatherForecastProjection" "" success
eventually "weather after deactivate (reactivation)" "/api/weatherforecast?pageSize=500" "$FID"
check "FAIL status unknown projector" 404 GET "/api/projections/status?name=NoSuchProjector"
check "FAIL rebuild unknown projector" 404 POST "/api/projections/rebuild?name=NoSuchProjector"
check "FAIL persist unknown projector" 404 POST "/api/projections/persist?name=NoSuchProjector"
check "FAIL snapshot unknown projector" 404 GET "/api/projections/snapshot?name=NoSuchProjector"
check "FAIL refresh unknown projector" 404 POST "/api/projections/refresh?name=NoSuchProjector"
check "FAIL deactivate unknown projector" 404 POST "/api/projections/deactivate?name=NoSuchProjector"
check "FAIL overwrite-version unknown projector" 404 POST "/api/projections/overwrite-version?name=NoSuchProjector&newVersion=x"
check "FAIL persist without name" "400|404" POST "/api/projections/persist"
check "debug health" 200 GET /api/debug/health
check "debug orleans test" 200 GET /api/debug/orleans/test
fi
check "debug events contains ReservationConfirmed" 200 GET "/api/debug/events" "" "StudentCreated|ReservationConfirmed"

# A forecast without the optional summary must not stop the UWMV catch-up (fixed in 11.0.1-preview02 / 10.25.1).
if [ "$MODE" = full ]; then
check "create forecast without summary (optional field)" 200 POST /api/inputweatherforecast "{\"location\":\"NoSummaryTown\",\"date\":\"2026-11-23\",\"temperatureC\":7}" '"success":true'
check "create forecast after the null-summary one" 200 POST /api/inputweatherforecast "{\"location\":\"AfterNullTown\",\"date\":\"2026-11-24\",\"temperatureC\":8,\"summary\":\"Cool\"}" '"success":true'
eventually "projection list shows NoSummaryTown" "/api/weatherforecast?pageSize=500" NoSummaryTown
eventually "UWMV shows NoSummaryTown (null summary)" "/api/weatherforecast-uwmv" NoSummaryTown
eventually "UWMV shows the forecast created after it" "/api/weatherforecast-uwmv" AfterNullTown
fi

# Replay runs asynchronously, so start it after all projection assertions.
check "rebuild WeatherForecastProjection" 200 POST "/api/projections/rebuild?name=WeatherForecastProjection" "" '"success":true'

echo "FAILS=$FAILS" | tee -a "$LOG"
grep -c '^PASS' "$TSV" | sed 's/^/PASS count: /'
grep -E '^(FAIL|INFO)' "$TSV"
[ "$FAILS" -gt 255 ] && exit 255
exit "$FAILS"
