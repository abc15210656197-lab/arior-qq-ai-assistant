# Active work 2026-11-12 ~18:02

User asks: keep long-term timetable with hide/show button; original right endpoint pinned to now (already source-correct and live confirmed); for historical-reference notices like English corner, look back at prior messages; hidden groups should default out of schedule summaries.

Root changes: AcademicDrawer.xaml/.cs + MainWindow.Academic.cs accept shared ClientPreferences, persisted show/hide timetable, week keeps past/completed timetable entries but ordinary events expire, home peek only future remaining courses and respects hidden choice. Navigation layout preserves button at narrow width. Added detail `重新核对` button/interface method. Root timetable tests 105 passed in timetable-visibility-20261112.trx.

Agents current: timetable_retention_audit owns historical reference lookup/extractor/context/community/wire fixes. Historical helper bounds to 60 days intersect existing authorization, prioritizes explicit replies, distinguishes old dated/temporary/mixed events. MUST finish ordinary COMMUNITY cross-batch history lookup and wire layer acceptance (AcademicContextFor originally rejected). It has paused edits while current test compiles; tell it to resume after result. timetable_preferences independently reviewing history and recheck; identified community gap and ambiguous subject/time issues, coordinated fixes. hidden_group_schedule completed hidden group scopes/display/queue/learning fixes plus single-item recheck Controller.Recheck.cs / Store.Recheck.cs, service tests.

Running unified tests session 96991, filter Academic|ConversationGrouping|ClientTimetablePreferences|WorkspacePreferences|RangeTimelineTests. TRX academic-timetable-history-20261112.trx. After first result: send agent resume, repair failures, run final after community + wire edits. Use D-drive env/receipt through eng/Enter-DevEnvironment.ps1 + DDrivePolicy New-DDriveBuildReceipt SDK10.0.400, finally remove receipt. No parallel builds.

Single recheck API public Task RecheckItemAsync(string itemId) on AcademicWorkflowController. Uses authorized AttachContext original enabledAt, one QQ source all matching editable scenes, candidate source proof, preserved manual/complete/ignored edits, conflicts remain review, cancellation on scope change. Does not touch global resummary queue. UI details button root implemented; not built/live yet.

Live old version: D:/QQ-AI-Assistant/App/release-20261112-090159-f125a50f5f20496583c5cf884474f9e1. Current sky ariorWindow id594410; user restarted since previous checkpoint. Persistent node globals sky/windowsNow/ariorWindow/ariorState available. Sky only for UI. At start user had 0 selected, drawer open timeline. Root closed drawer, searched 南京大学英语俱乐部, selected checkbox only this group for authorized read. Sidebar search remains this name, one selected. Current active MCP scope 1f538dde-1e95-415e-a42b-51df23f7fed7 [2026-11-05T16:00Z,2026-11-12T09:42:04Z], group1107234129, allow_context=false. Use qq_search_messages, not context. No private DB direct reads.

Actual user example read via authorized MCP:
- 11/11 22:00:42 Jerry msg_native_e729c5c9798f56f19df4e3632430e70820e5bbf68f137cb18d4f7baa463644f1: @3769611952 [回复1343142132] 有的有的 和之前安排一样 周六晚上在仙林 周日晚上在鼓楼.
- Explicitly replying to 11/11 17:50:43 这周末还有口语角了吗 (msg_native_578c1f2e48d09c509af54be3fac5e3d9bc3c9245b7dec8b63c8cf6326c30c962).
- 11/6 20:45 last-week notice: English corner 11/8 Sunday19:00–20:30 at仙1-303. 21:51 clarifies midterms caused Gulou cancellation one week and Xianlin moved to Sunday. Cannot copy dated exception into this week.
- 11/9 19:50 NEC board member interview 11/14 Sat evening Xianlin,11/15 Sun evening Gulou; format resembles English corner. Must not merge as same event merely matching campus/weekdays.
Expected actual recheck at least restore name口语角 and date11/14/11/15 evenings/campus if model validates, keep uncertainty of precise time/place without reliable old recurring evidence and retain community review.

After final tests install via eng/Install-VersionedLive.ps1 -NextLaunch -> outputs/new receipt; close old using sky Alt+F4 only after confirming no user draft/activeAI, start native receipt exe --live using Start-Process -WindowStyle Hidden. Verify process path/hash. UI verify full week now retainsMon–Thu courses; Hide only courses, file showTimetable false; restart to prove persisted hidden choice then Show (leave visible and pref true). Recheck this QQ source once via UI details button, wait actual model completion, inspect both scenes/source. Avoid RefreshAll (many calls). Verify right handles still show止现在 at rail end. Hidden-group behavior unit tests + live current scope/display check without arbitrarily toggling user's hidden groups. Restore initial 0 selection/search empty unless newer user action changes it.

Memory used earlier MEMORY.md99 D-drive build/versioned install; final must append required memory citation (rollout01a01e8f-0adb-7b81-91de-a2542a8109a3). No memory updates authorized. Keep Chinese commentary <=60s, no redundant approval/questions, complete install and actual verification. D free28.6GB at17:47.

## Final code/tests ready ~18:16

All code complete, independently reviewed; no more features to add. Community ordinary cross-batch reader, wire, and bound historical Store evidence are implemented. Added `AcademicCommunityHistoryIntegrationTests` uses actual synthetic encrypted archive, across three-hour cursor, saves+reopens proof, scope/quote rejection. All five integration cases pass.

Broad second run session66381 finished561pass1failure0skip; failure was new recheck test fixture incorrectly used weekday in ScheduleWording, fixed to "晚上" with separate Date. Targeted final run session54562 passed45/45 (AcademicItemRecheckTests, AcademicHistoricalReferenceTests, AcademicCommunityHistoryIntegrationTests, AcademicSummaryContractTests), no skips/failures. TRX academic-history-integration-final-20261112.trx. Merged TRX outcomes by testName report565 unique names, all now passing. Root earlier105 timetable-specific tests also passed.

Installer is running session53929: eng/Install-VersionedLive.ps1 -NextLaunch; will save receipt outputs/academic-timetable-history-install-20261112.json. Need poll completion. App was closed by user during interruption; fresh sky.list_windows found no Arior and Get-Process QqAiAssistant.App empty. No need close old app before launch. Launch verified receipt NativeEntryPath --live with -WindowStyle Hidden, verify process path/hash, then actual UI tests and single real recheck as above.

## Installed, UI handoff pending ~18:23

Installer completed. Installed/active release `D:\QQ-AI-Assistant\App\release-20261112-101919-68d552e988ff43829475546d24a54717`; PID44940 started --live. ManifestSHA618AC2BB00BE58B84FD44A91A14F5AA7BD0B273B9248875171D44FBE5D4DC952. DLLSHA9B441847E4D0BEB27398A8E1DEF3143B7C847FFAC24DDBF96FEED14B6AE00C8B matches tested build.

Sky current ariorWindow id36245934 points startup window. StartupSkip index6 (stale now, MUST refresh before action). UIA showed initialDdrive check then QQ restore. Screenshot includes a foreground unrelated Tencent mobile engine uninstall confirmation; DO NOT interact with that window. Sky clickStartupSkip and activateWindow failed `failed to activate captured window`. Refreshed list/windows and retried activation once; failed again. Following skill recovery guidance STOP APP INPUT until external state changes. No JS reset needed, no shell UI hacks. No actual timetable hide/restart verification or real-model recheck has happened yet.

Pending async user question sent: 新版已安装，但窗口操作返回“failed to activate captured window”，暂时无法完成界面核对。请手动把Arior切到前台并进入工作台，完成后回复“已打开”，我继续检查课表按钮和口语角条目。 Suggested已打开. Toolaccepted is NOT user reply. Wait for actual reply/new state before dependent UI actions.

## User opened; real UI verification underway ~18:39

User replied 已打开. Sky works now. Verified full week11/9–11/15 shows15 course rows including Mon–Thu already finished. Hide button removes all course rows while keeping Friday exchange event. Read preference false. Gracefully restarted viaSkyAltF4; launched same release with -WindowStyle Normal (interactive UI). PID41652. Confirmed restart displays显示课表 and no courses, homepreview likewise excludes courses. Clicked显示课表,15courses restored and preference read true. Leave visible. End rail still止现在 pinned to right after restart. Selected conversations0, search empty (user's starting state preserved).

Current sky ariorWindow id1445556 (main). Old windowsNext/startup IDs stale. Opened timeline; scrolled by repeated sky.scroll (one invocation moves72px regardlesslarge delta). First English corner item详情与来源 expanded. Source matches msg_native_e729... fullidabove. Clicked重新核对 index654 at18:38:59; confirmed fresh screenshot/accessible WorkflowStatus 正在回查这条通知及同群的历史安排… andbuttondisabled. This is the ONE authorized actual model call for both scenes; do not clickagain whilepending. Wait/pollstatus theninspectnewtitle,date,source. Currentmodelprocessing; no error observed as18:39:10.

UIA often one snapshot stale: after action get_text snapshot then a subsequent snapshot updates. For click with coordinate screenshot0 use ariorWindow directly; do not reference ariorState before a `var ariorState` declaration later in same cell (node redeclaration resets binding before input). A headerpreview button'sUIA center is off-window; clickactual visible right edge x1210,y155 fromfreshscreenshot instead. For newwindow indexedclick mayrequire screenshot-backed capture to populategeometry. Don't reuse IDs afterrestart.

## Actual model result exposed remaining issue ~18:40–18:44

Single recheck completed18:40:01, status已核对此通知的2项安排，更新2项。Both DisplayTitles now 鼓楼校区英语口语角/仙林校区英语口语角, BUT dates stillnull withRule未能从原文核实这项安排的日期, and oldDetails可能与此前口语角询问有关… retained. Do not claim actual schedules corrected yet.

OpenedGulou详情 after result (index723 then button重新核对770, stale now refresh). UIEvidence confirms entire exact no-comma sentence: 有的有的 和之前安排一样 周六晚上在仙林 周日晚上在鼓楼. OldValue.Title from displayedchangehistory is周日晚上在鼓楼 (DisplayTitle had日程待核对). No direct DB reading needed; sourceproofUIA.

Delegated historyagent again: it identified real rootcause GroundedDate can validate date_quote周六/周日 but ReadSchedule entire evidence has2dates andreturnsnull, then date!=inferred.Date clearsdate. It is adding MINIMAL unique currentdate+venue scene split for unpunctuated two-occurrence sentence andsynthetictests; no hardcodedactivity names. preferencesagent independently reviewing scene uniqueness/conflict guards. Wait ready, run targetedAcademicNotice*/Historical/ItemRecheck/CommunityHistory/Store/SummaryContract tests, installnewversion and ONE furtheractualrecheck to verify dates.

hidden_group_schedule alreadyReady: changedStore.Recheck.cs Details merge: candidateDetails present ->new; ifnull keepoldDetails onlyifverbatimgrounded in original/new evidence orschedule quote, elseclearoldmodelguess. PreviousValues retained, manualskipunchanged. Added2tests inAcademicItemRecheckTests. No buildyet. No activeunifiedsessions now. Lastactive release remains101919 above; nextinstallreceiptnewfilename toavoidambiguity.

User updated honestly: namefoundbutdatesstillpending; explainedsame-sentence two-venue date conflict andfixinprogress. Keepcommentarywithin60sec. Timetable/hide/restart/rightend UI verification DONE, donotretest/restartextra beyondneededupdate. Preference showTimetable=true. No extra model evaluations apartfromsecondcorrectedrecheck.
