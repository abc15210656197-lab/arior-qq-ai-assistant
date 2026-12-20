<p align="center">
  <img src="src/QqAiAssistant.App/Assets/Brand/FinalMotion/Logo.png" alt="" width="88">
</p>

# Arior

**A Windows study planner for students who get their course announcements on QQ.**

Which lab session did you sign up for? Did the instructor move it, or did someone just forward an old notice? Arior brings assignments, sign-ups, and events from multiple QQ groups into one weekly calendar alongside your classes. Open a card to see what changed and read the message behind it.

[User guide (中文)](docs/live-user-guide.md) · [Architecture (中文)](docs/architecture.md) · [Build and test](#build-and-test)

## One workshop, four messages

Imagine the following announcements arriving over several days. The example is fictional.

| What arrives in QQ | What to look for in Arior |
| --- | --- |
| **Monday** · “Sign up by Thursday at 9 pm. Choose Saturday morning or afternoon.” | One workshop card with a registration deadline and two session choices. |
| **Wednesday** · “The afternoon session has moved to Room 304.” | The room change belongs to the afternoon session. Check its source before adding that session to your calendar. |
| **Friday** · A classmate forwards Monday’s announcement. | Registration has closed. The workshop is still ahead. The original deadline and the selected session remain separate. |
| **Saturday** · “This afternoon’s workshop is cancelled.” | Review the cancellation against the earlier messages. The morning session is a separate choice. |

The **update history** keeps earlier notices attached to the item. The **evidence** view shows the quoted text and lets you open the original message. If two notices disagree, you can check the wording before accepting a proposed change.

## What you can do

- **Review what applies to you.** Inspect the intended audience, time, location, and submission instructions. Mark items as read, put them on hold, or dismiss notices meant for another class.
- **Plan the week.** Compare registration windows, assignment deadlines, and event sessions with your timetable. Choose the sessions you intend to attend.
- **Ask a focused question.** Select groups and a date range, then ask something like *“Which assignments changed after Tuesday?”* Follow the citations back to the conversation.
- **Check uncertain details.** Arior compares quoted text with archived messages locally. A matching quote can still be interpreted incorrectly. Pay particular attention to ambiguous times, cancellations, and similar announcements that may have been merged.

## Where the data goes

1. A local [OneBot gateway](src/QqAiAssistant.OneBotGateway/README.md) reads messages available to the signed-in QQ account through a third-party client. Its interface does not send messages, mark them as read in QQ, or administer groups.
2. Arior stores the message archive in an encrypted database on the Windows machine. Windows DPAPI protects the archive key for the current user.
3. For AI organization and questions, Arior can send original messages and supporting material within the authorized scope to the configured model provider. **Local storage does not make model processing offline.** Review the selected conversations and provider settings before enabling these features.

## Build and test

Arior is a Windows desktop prototype with a Chinese interface, built with C#, WPF, and .NET 10. Live use requires a compatible local QQ integration and a configured model provider. Provider charges may apply.

The repository uses **PowerShell 7**, the pinned **.NET SDK 10.0.400**, and a dedicated `D:\QQ-AI-Assistant` directory for tooling, dependencies, build outputs, and test data. Run the following from the repository root in PowerShell 7 on Windows x64.

```powershell
# Bootstrap the pinned SDK, restore packages, and build.
./eng/Invoke-Build.ps1 -Configuration Release

# Run the tests against that build.
./eng/Invoke-Test.ps1 -Configuration Release -UseExistingBuild
```

After editing the source, omit `-UseExistingBuild` to rebuild before testing. The scripts enforce the project's drive and build checks. See the [build policy](AGENTS.md) and [engine build notes](eng/harness/README.md) for machine-specific requirements. A source build alone does not configure a live QQ session.

## Inside the repository

| Area | Entry point |
| --- | --- |
| Notification extraction, validation, and updates | [Academic workflow](src/QqAiAssistant.App/Services/AcademicWorkflow) |
| Cards, source views, and weekly calendar | [WPF presentation](src/QqAiAssistant.App/Presentation) |
| Local archive and retrieval | [Windows storage](src/QqAiAssistant.Platform.Windows/Storage) · [Search](src/QqAiAssistant.Search) |
| Synthetic regression cases and interactive card previews | [Prompt regression cases](tests/Fixtures/AcademicPromptRegression/README.md) · [CardLab](tests/QqAiAssistant.CardLab/README.md) |

## Project background

Arior grew out of a first-year student's experience following more than 40 university QQ groups. The author submitted Arior to the university round of the Challenge Cup student research competition. The student defined the workflows and privacy boundaries, evaluated design choices, and tested the application in daily use. AI coding agents wrote the implementation under the student's direction.

The project has been used by its author. Automated tests and synthetic cases help catch regressions. Accuracy and time savings across a wider student population have yet to be measured.
