> Converted from `Claude outputs/EchoWave_Low_Level_Design.docx` (version 1.1, 12 November 2026) with pandoc 2.12.
> The .docx is the source of truth. Only the code blocks in 5.5 and 9.5 were reformatted by hand.

<img src="lld/media/1ad8a0e5f125a87b91d7aea81f4443ecfa0d5631.png" title="Woosong University" style="width:3.125in;height:0.52083in" alt="Woosong University logo" />

DEPARTMENT OF AI & BIG DATA · CAPSTONE DESIGN PROJECT

**Low Level Design**

(LLD)

**AI-Based Efficient Annotation Platform for Ultrasound**

Industry partner: Samsung R&D Institute Bangladesh (SRBD)

**Team EchoWave · Team 1**

|                 |                |
|-----------------|----------------|
| **Member**      | **Student ID** |
| \[Member name\] | \[Student ID\] |
| \[Member name\] | \[Student ID\] |
| \[Member name\] | \[Student ID\] |
| \[Member name\] | \[Student ID\] |
| \[Member name\] | \[Student ID\] |

Woosong University · Session 03, September – December 2026

Version 1.1 · 12 November 2026

**Table of Contents**

<table><tbody><tr class="odd"><td><p><strong>1. Introduction</strong></p><blockquote><p>1.1 Purpose</p><p>1.2 Scope</p><p>1.3 Intended Audience</p><p>1.4 Reference</p><p>1.5 Definitions and Abbreviations</p></blockquote><p><strong>2. System Overview</strong></p><blockquote><p>2.1 System Summary</p><p>2.2 Design Goals and Assumptions</p><p>2.3 Constraints</p></blockquote><p><strong>3. Detailed Functional Design</strong></p><blockquote><p>3.1 Functional Decomposition</p><p>3.2 Detailed Feature Description</p><p>3.3 Input and Output Definition</p><p>3.4 Error and Exception Handling</p></blockquote><p><strong>4. System Use Cases</strong></p><blockquote><p>4.1 Use Case List</p><p>4.2 Detailed Use Case Specifications</p><p>4.3 Use Case Diagram</p></blockquote><p><strong>5. Module / Component Detailed Design</strong></p><blockquote><p>5.1 Module Overview</p><p>5.2 Detailed Module Description</p><p>5.3 Responsibilities of Each Module</p><p>5.4 Interactions Between Modules</p><p>5.5 Internal Interfaces</p></blockquote></td><td><p><strong>6. Class Design</strong></p><blockquote><p>6.1 Class Identification</p><p>6.2 Class Responsibilities</p><p>6.3 Attributes and Methods</p><p>6.4 Relationships Between Classes</p><p>6.5 Class Diagram</p></blockquote><p><strong>7. Sequence Design</strong></p><blockquote><p>7.1 Key Interaction Scenarios</p><p>7.2 Sequence Diagram for Major Use Case</p><p>7.3 Message Flow Description</p><p>7.4 Object Interaction Details</p><p>7.5 Sequence Diagram</p></blockquote><p><strong>8. Activity Design</strong></p><blockquote><p>8.1 Activity Flow Overview</p><p>8.2 Activity Diagram for Major Processes</p><p>8.3 Decision Points and Branch Conditions</p><p>8.4 Parallel and Exception Flows</p><p>8.5 Activity Diagram</p></blockquote><p><strong>9. Data Design</strong></p><blockquote><p>9.1 Data Objects and Structures</p><p>9.2 Database tables / Entities</p><p>9.3 Data Dictionary</p><p>9.4 Data Validation Rules</p><p>9.5 File / Data Storage Design</p></blockquote><p><strong>10. Interface Design</strong></p><blockquote><p>10.1 User Interface Details</p><p>10.2 External Interface Design</p><p>10.3 API/Service Interface</p><p>10.4 Input Forms and Output Screens</p></blockquote><p><strong>11. Exception and Error Handling Design</strong></p><blockquote><p>11.1 Error Scenarios</p><p>11.2 Recovery Mechanisms</p><p>11.3 Logging and Monitoring</p></blockquote></td></tr></tbody></table>

1\. Introduction

1.1 Purpose

This Low-Level Design (LLD) describes how the AI-Based Efficient Annotation Platform for Ultrasound will be built. It turns the requirements, use cases and wireframes into modules, classes, interactions, data structures and interfaces that the team can implement and test.

1.2 Scope

The LLD covers the semester prototype: cine-loop upload, anchor (key) frame selection, manual annotation, AI propagation, quality assessment, expert review, approval and export. It includes the use cases, module and class design, the main sequence and activity flows, the data model, the interfaces and error handling. The overall architecture is shown as an overview only.

1.3 Intended Audience

-   WPF client and ASP.NET Core developers

-   AI engineers working on propagation and quality assessment

-   Test engineers writing the test cases

-   SRBD mentors and the course professor

1.4 Reference

-   Functional and Non-functional Requirements, revision 2

-   Use Case Specification and Use Case Diagram, revision 2

-   Wireframes, revision 2 (screens 1–12)

-   Project Proposal and High-Level Design (HLD)

-   CAMUS echocardiography dataset: Leclerc et al., IEEE Transactions on Medical Imaging, 2019

-   SAM 2 and MedSAM2 model documentation

1.5 Definitions and Abbreviations

|                               |                                                                                                                      |
|-------------------------------|----------------------------------------------------------------------------------------------------------------------|
| **Term**                      | **Meaning**                                                                                                          |
| **Cine loop**                 | One ultrasound clip, decoded into numbered frames. In CAMUS, a half-cycle sequence from end-diastole to end-systole. |
| **Anchor frame**              | A frame annotated by hand (called a key frame in the requirements).                                                  |
| **Trusted frame**             | An anchor frame, or a frame the Expert Reviewer has accepted or corrected. Propagation never overwrites it.          |
| **Reliability score (R)**     | Per-frame score from 0 to 1 built from normalized uncertainty (U) and forward-backward agreement (A).                |
| **Flagged frame**             | A propagated frame with R below the reliability threshold; it goes to the Expert Reviewer.                           |
| **ED, ES**                    | End-diastole (heart filled) and end-systole (heart contracted)                                                       |
| **LV cavity, myocardium, LA** | Left-ventricle cavity, the muscle wall around it, and left atrium (CAMUS labels 1, 2, 3)                             |
| **SAM 2, MedSAM2, U-Net**     | Pretrained video segmentation models (general and medical), and the team’s segmentation network trained on CAMUS     |
| **Dice**                      | Overlap measure 2\|X∩Y\| / (\|X\| + \|Y\|), from 0 (no overlap) to 1 (identical)                                     |

2\. System Overview

2.1 System Summary

An Annotator draws the target structure on a few anchor frames of a cine loop. A segmentation model fills in the frames in between, and the system scores every propagated frame. The Expert Reviewer inspects only the frames below the reliability threshold, accepts or corrects them, and approves the loop. Only approved sets can be exported.

The system has three parts (Figure 1): a WPF desktop client, an ASP.NET Core Web API that holds the business rules, the database and the files, and a Python FastAPI service that runs the PyTorch model. The client talks only to the API; the API reaches the model through one interface, IPropagationService.

<img src="lld/media/13b842bb12e72fe6242bec7ef78856b0fe7be2bc.png" title="Figure 1" style="width:4.5in;height:3.21875in" alt="System overview" />

**Figure 1.** *System overview*

2.2 Design Goals and Assumptions

**Goals:** hand annotation only on anchor frames; expert review only on flagged frames; no approval without an Expert Reviewer; every mask traceable to its frame, author or model, and version; the model replaceable without changing the client or the rules.

**Assumptions:** development and evaluation use the CAMUS dataset: 500 patients, 2-chamber and 4-chamber views, half-cycle cine loops of about 10 to 30 frames with a reference mask on every frame (labels 0 background, 1 LV cavity, 2 myocardium, 3 left atrium). Patients 1–400 are used for training, 401–450 for validation and 451–500 for testing. Loops may also arrive as MPEG/MPG files or image sequences of 2 to 300 frames. Each task has one target structure, one Annotator and one Expert Reviewer.

2.3 Constraints

-   Stack: WPF and ASP.NET Core on .NET 8, EF Core with PostgreSQL 16, Python with PyTorch, OpenCV and FastAPI.

-   Patient data stays on team or university machines; no cloud services.

-   No GPU is guaranteed, and SAM 2 is supported on Linux (WSL2 on Windows); the configuration below handles both.

**Deployment and inference path.** The configuration below has been chosen so that the prototype runs on the team’s own machines. The first integration milestone is one working path from client to API to Python service to stored masks, shown with the CAMUS U-Net (already trained and running on the team’s machine) before SAM 2 and the review workflow are connected.

|                    |                                                                                                                                                                                                                                                                                                                                                                                           |
|--------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Item**           | **Decision**                                                                                                                                                                                                                                                                                                                                                                              |
| **Machines**       | Windows PC: WPF client, ASP.NET Core API, PostgreSQL (or the school’s database). School GPU server (JupyterHub, Ubuntu 24.04, NVIDIA GB10, PyTorch with CUDA): training, evaluation and SAM 2 runs. Live Python service: on the same PC (native Python for the U-Net, WSL2 for SAM 2), on the team’s Mac, or on the school server once the API can reach it through a proxy or open port. |
| **File exchange**  | No shared folder. The API sends an interval’s frames and anchor masks inside the request (PNG files, a few MB per CAMUS loop) and receives the masks, U and A in the reply. Only the API writes to storage.                                                                                                                                                                               |
| **Model loading**  | The service loads one configured model file at start-up. GET /v1/health reports the model, version and device; the client keeps Run propagation disabled until the service is ready.                                                                                                                                                                                                      |
| **CPU/GPU**        | The service uses a CUDA GPU if present, else Apple MPS, else CPU. Results are the same; on CPU each interval takes longer, so its timeout is set from measured times.                                                                                                                                                                                                                     |
| **Model fallback** | If SAM 2 cannot run on the target machine, the CAMUS U-Net segments each frame on its own (anchor masks are kept). Agreement A is then unavailable and R follows the rules in Section 3.2.                                                                                                                                                                                                |

3\. Detailed Functional Design

3.1 Functional Decomposition

|                             |                                              |                  |                       |
|-----------------------------|----------------------------------------------|------------------|-----------------------|
| **Function area**           | **Sub-functions**                            | **Requirements** | **Use cases**         |
| Data and case management    | Datasets, upload, status tracking            | FR-DC            | UC-01, 02, 06         |
| User and task management    | Accounts, roles, task assignment             | FR-UT            | UC-03, 05             |
| Input and preprocessing     | Validation, frame extraction, ordering       | FR-IP            | UC-02, 07             |
| Anchor frame selection      | Change score, proposal, add/remove           | FR-KF            | UC-08, 13             |
| Annotation                  | Mask and ROI drawing, revisions              | FR-AN            | UC-09                 |
| Propagation                 | Forward and backward passes, fusion          | FR-AP            | UC-10, 14             |
| Quality assessment          | Uncertainty, agreement, score, flags         | FR-QA            | UC-04, 15             |
| Review and correction       | Queue, accept, correct, re-propagate, return | FR-RC            | UC-17–21              |
| Submission, history, export | Versions, completeness, approval, export     | FR-SH            | UC-11, 12, 16, 22, 23 |

3.2 Detailed Feature Description

**Upload.** Frames are stored as 8-bit grayscale PNG files numbered from 0 (NIfTI files such as CAMUS are decoded by the Python service). Files that cannot be decoded, or have fewer than two frames, are rejected one by one.

**Anchor proposal.** The first and last frames (ED and ES for CAMUS) are always anchors, so the default minimum is 2. Frames are downsampled to 128 × 128 and blurred; the change score of frame i is the mean absolute difference from frame i − 1. Any interval holding more than 25% of the total change gets an extra anchor where half of its change has built up, as long as anchors stay within 20% of the frames.

**Annotation.** Masks are PNG files at frame size with 0 for background and 255 for the task’s structure. Every save creates a new revision, and changing an anchor after propagation marks its two neighbouring intervals out of date. ROI boxes (x, y, width, height) can be drawn, edited and stored on any frame, but in the prototype only masks are propagated:

|                                      |                       |                                                                                      |
|--------------------------------------|-----------------------|--------------------------------------------------------------------------------------|
| **Function**                         | **Segmentation mask** | **ROI box**                                                                          |
| Propagation between anchors          | Prototype             | Future: box used as a SAM 2 prompt, mask converted back to a box                     |
| Uncertainty, agreement, score, flags | Prototype             | Future (agreement as box overlap)                                                    |
| Review, versions, approval, export   | Prototype             | Prototype: every frame drawn by hand; reviewer accepts or corrects; exported as JSON |

**Propagation.** With SAM 2, each interval \[a, b\] is propagated forward from a and backward from b in two separate runs. The model returns mask scores (logits turned into 0–1 values with a sigmoid), fused by distance to each anchor: S(f) = ((b − f) s\_fwd(f) + (f − a) s\_bwd(f)) / (b − a), and mask(f) = S(f) ≥ 0.5. With the U-Net fallback, each frame between the anchors is segmented on its own and the task’s label is kept.

**Quality assessment.** For each pixel the service takes the model’s class probabilities p (sigmoid scores for SAM 2, the average of 10 dropout-enabled passes for the U-Net) and computes entropy H = −Σ p log p, divided by log K, where K is the number of classes the model outputs (2 for SAM 2, 4 for the U-Net). This gives a value from 0 to 1. U is the mean of that value in a band 3 pixels either side of the predicted contour, where errors occur. A is the Dice overlap of the forward and backward masks. R combines them, with w = 0.5 as the starting weight; an empty mask always gets R = 0:

|                                                         |                                    |                                                     |
|---------------------------------------------------------|------------------------------------|-----------------------------------------------------|
| **Situation**                                           | **Reliability score**              | **Flag reason shown**                               |
| U and A both available                                  | R = w(1 − U) + (1 − w)A            | High uncertainty or low agreement (the weaker part) |
| A unavailable (one direction failed, or U-Net fallback) | R = 1 − U                          | Agreement unavailable                               |
| U unavailable (model returns hard masks only)           | R = A                              | Uncertainty unavailable                             |
| Neither available                                       | Not computed; frame always flagged | Score unavailable                                   |

A frame is flagged when R is below the threshold. The threshold starts at 0.80 and is stored per dataset and per target structure, because the thin myocardium scores lower than the LV cavity; a task may override it. The weight and thresholds are set and checked against real errors using the CAMUS reference masks, which cover every frame of each loop:

1.  On the validation patients (401–450), propagate from the ED and ES masks and compute the true Dice of every propagated frame.

2.  Try w from 0 to 1 in steps of 0.1. For each structure, pick the threshold that flags at least 90% of frames with true Dice below 0.80 (NFR-AC-03) while flagging the fewest good frames.

3.  Report the rank correlation between R and true Dice, the share of bad frames caught and the share of all frames sent to review. Confirm once on the test patients (451–500).

4.  If R predicts errors poorly for a structure, raise that structure’s threshold so more frames are reviewed, rather than trusting the score.

**Review and re-propagation.** The reviewer decides each flagged frame, lowest score first. These rules decide what happens to the other frames:

1.  Accepting or correcting a frame makes it a trusted frame; a corrected frame becomes an anchor for any later propagation.

2.  Rejecting frame f re-propagates the interval from the nearest trusted frame before f to the nearest trusted frame after f.

3.  Only untrusted frames inside that interval are regenerated. Trusted frames are sent as anchors and never overwritten.

4.  Decisions already made stay valid, because only undecided frames change. The rejected frame’s decision is recorded as Re-propagated.

5.  Regenerated frames are re-scored; those below the threshold join the queue in score order, and the rejected frame always returns for a decision.

6.  If the run fails or is cancelled, the earlier masks stay current and nothing in the interval changes.

**Approval and export.** Approval runs five completeness checks, writes the approved version and locks the loop. Export reads approved versions only.

3.3 Input and Output Definition

|                      |                                        |                                                      |
|----------------------|----------------------------------------|------------------------------------------------------|
| **Function**         | **Input**                              | **Output**                                           |
| Upload               | MPEG/MPG, image sequence or NIfTI file | Cine loop with numbered PNG frames                   |
| Annotate             | Frame index, mask or ROI box           | Annotation revision (PNG mask or ROI JSON)           |
| Propagate and assess | Frames, trusted masks, threshold       | Fused, forward and backward masks; U, A, R, flag     |
| Submit / approve     | Complete annotation set                | Submitted / approved version (manifest.json + masks) |
| Export               | Approved loop, task or dataset         | ZIP: manifest.json, masks/, review\_log.csv          |

3.4 Error and Exception Handling

Input, role and status are checked before anything is written. Each state change runs in one database transaction. A failed or cancelled propagation keeps the previous annotations. Section 11 lists the error scenarios.

4\. System Use Cases

4.1 Use Case List

|        |                                         |           |        |                                          |                   |
|--------|-----------------------------------------|-----------|--------|------------------------------------------|-------------------|
| **ID** | **Use case**                            | **Actor** | **ID** | **Use case**                             | **Actor**         |
| UC-01  | Create and Manage Dataset               | Manager   | UC-13  | Propose Anchor Frames                    | Included          |
| UC-02  | Upload Cine Loops                       | Manager   | UC-14  | Propagate Annotations Across an Interval | Included          |
| UC-03  | Manage User Accounts                    | Manager   | UC-15  | Assess Reliability and Flag Frames       | Included          |
| UC-04  | Configure Dataset Reliability Threshold | Manager   | UC-16  | Run Completeness Check                   | Included          |
| UC-05  | Create and Assign Annotation Task       | Manager   | UC-17  | Select Case from Review Queue            | Reviewer          |
| UC-06  | View Dataset, Task and Cine Loop Status | Manager   | UC-18  | Review Flagged Frame                     | Reviewer          |
| UC-07  | Open Assigned Task and View Cine Loop   | Annotator | UC-19  | Correct Annotation                       | Reviewer          |
| UC-08  | Review and Adjust Anchor Frames         | Annotator | UC-20  | Reject and Re-propagate Interval         | Reviewer          |
| UC-09  | Annotate Anchor Frames                  | Annotator | UC-21  | Return Set to Annotator for Correction   | Reviewer          |
| UC-10  | Run Propagation                         | Annotator | UC-22  | Approve Annotation Set                   | Reviewer          |
| UC-11  | Check Quality and Submit Annotation Set | Annotator | UC-23  | Export Approved Set                      | Manager, Reviewer |
| UC-12  | Correct and Resubmit a Returned Set     | Annotator |        |                                          |                   |

UC-13 to UC-16 have no actor: the system performs them when an actor’s use case includes them.

4.2 Detailed Use Case Specifications

The three use cases below carry the main workflow. The other twenty, including submission (UC-11), are specified in the Use Case Specification, revision 2.

1\. Run Propagation

<table><tbody><tr class="odd"><td><strong>ID</strong></td><td>UC-10</td></tr><tr class="even"><td><strong>Actor</strong></td><td>Annotator</td></tr><tr class="odd"><td><strong>Preconditions</strong></td><td>The cine loop is In progress and every anchor frame carries a manual annotation.</td></tr><tr class="even"><td><strong>Trigger</strong></td><td>The Annotator selects Run propagation.</td></tr><tr class="odd"><td><strong>Main Flow</strong></td><td><p>1. System confirms every anchor frame is annotated and the AI service is ready.</p><p>2. For each interval, system propagates forward and backward and fuses the result (UC-14).</p><p>3. System scores and flags the propagated frames (UC-15).</p><p>4. System shows each frame’s reliability score and the flagged frames.</p></td></tr><tr class="even"><td><strong>Alternative Flow</strong></td><td>Anchor not annotated &gt; Run propagation stays disabled and the anchors are named. Interval fails &gt; its previous annotations are kept and submission stays blocked.</td></tr><tr class="odd"><td><strong>Postconditions</strong></td><td>Every frame has an annotation and a score; frames below the threshold are flagged.</td></tr></tbody></table>

2\. Review Flagged Frame

<table><tbody><tr class="odd"><td><strong>ID</strong></td><td>UC-18</td></tr><tr class="even"><td><strong>Actor</strong></td><td>Expert Reviewer</td></tr><tr class="odd"><td><strong>Preconditions</strong></td><td>The cine loop is Under review and has at least one flagged frame without a decision.</td></tr><tr class="even"><td><strong>Trigger</strong></td><td>The Expert Reviewer opens the cine loop from My reviews (UC-17).</td></tr><tr class="odd"><td><strong>Main Flow</strong></td><td><p>1. System lists flagged frames, lowest score first.</p><p>2. Reviewer opens a frame and sees its mask, score, uncertainty, agreement and source anchors.</p><p>3. Reviewer accepts it, corrects it (UC-19), or rejects it and re-propagates its interval (UC-20).</p><p>4. System records the decision with reviewer and time, marks accepted or corrected frames as trusted, and opens the next frame.</p></td></tr><tr class="even"><td><strong>Alternative Flow</strong></td><td>Frame rejected &gt; the interval between the nearest trusted frames is re-propagated and new flags join the queue. An anchor itself is wrong &gt; reviewer returns the set to the Annotator with a reason (UC-21).</td></tr><tr class="odd"><td><strong>Postconditions</strong></td><td>Every reviewed flagged frame has a recorded decision.</td></tr></tbody></table>

3\. Approve Annotation Set

<table><tbody><tr class="odd"><td><strong>ID</strong></td><td>UC-22</td></tr><tr class="even"><td><strong>Actor</strong></td><td>Expert Reviewer</td></tr><tr class="odd"><td><strong>Preconditions</strong></td><td>The cine loop is Under review.</td></tr><tr class="even"><td><strong>Trigger</strong></td><td>Reviewer opens the approval screen.</td></tr><tr class="odd"><td><strong>Main Flow</strong></td><td><p>1. System runs the five completeness checks (UC-16).</p><p>2. Reviewer selects Approve and confirms.</p><p>3. System re-runs the checks, writes the approved version (submitted version plus review revisions) and locks the loop.</p><p>4. Loop becomes Approved; export becomes available; task and dataset complete when all their loops are approved.</p></td></tr><tr class="even"><td><strong>Alternative Flow</strong></td><td>A check fails &gt; Approve stays disabled and the failing checks are listed.</td></tr><tr class="odd"><td><strong>Postconditions</strong></td><td>The loop is Approved and locked with an immutable approved version.</td></tr></tbody></table>

4.3 Use Case Diagram

<img src="lld/media/0e0e497ad7e313bcf66ef87561e2a608ac9802fc.png" title="Figure 2" style="width:5.9375in;height:4.52083in" alt="Use case diagram" />

**Figure 2.** *Use case diagram*

5\. Module / Component Detailed Design

5.1 Module Overview

The backend is one ASP.NET Core application in four projects: Api (controllers), Application (services and interfaces), Domain (entities and rules) and Infrastructure (database, file storage, model client, background worker). The WPF client calls only the Api over REST. Infrastructure calls the Python inference service over HTTP and is the only part that touches PostgreSQL and the file storage. Nine modules sit across these layers (5.2).

5.2 Detailed Module Description

|                           |                                                                  |                                                                                        |
|---------------------------|------------------------------------------------------------------|----------------------------------------------------------------------------------------|
| **Module**                | **Main classes**                                                 | **Description**                                                                        |
| **M1 Account**            | AuthService, AccountService                                      | Sign-in with JWT, roles, suspension                                                    |
| **M2 Dataset & Ingest**   | DatasetService, IngestService, FrameDecoder                      | Datasets, upload, decoding (MPEG and images in the API, NIfTI via the Python service)  |
| **M3 Task**               | TaskService                                                      | Tasks, target structure, annotation type, assignees, threshold override                |
| **M4 Annotation**         | AnchorSelectionService, AnnotationService                        | Anchor proposal, masks and ROI boxes, revisions                                        |
| **M5 Propagation**        | PropagationJobService, PropagationJobWorker, IPropagationService | Jobs, intervals, calls to the Python service, cancel and retry                         |
| **M6 Quality**            | QualityAssessmentService                                         | R score with its fallback rules, per-structure threshold, flags and reasons            |
| **M7 Review**             | ReviewService                                                    | Flagged queue, decisions, corrections, trusted frames, re-propagation interval, return |
| **M8 Version & Approval** | SubmissionService, CompletenessChecker, ApprovalService          | Loop states, submitted and approved versions, completeness checks                      |
| **M9 Export**             | ExportService                                                    | Packages approved versions only                                                        |

5.3 Responsibilities of Each Module

Each module owns its tables and is the only one that changes them: M1 users; M2 datasets, cine loops and frames; M3 tasks; M4 anchors, annotations and revisions; M5 propagation jobs and frame results; M7 review decisions and returns; M8 set versions and loop status; M9 export jobs. M6 writes scores and flags onto frame results. Every module writes to the audit log. The Python service owns no data: it receives frames and masks in each request and returns results.

5.4 Interactions Between Modules

|                       |                |                                                                                 |
|-----------------------|----------------|---------------------------------------------------------------------------------|
| **From**              | **To**         | **Interaction**                                                                 |
| M4 Annotation         | M5 Propagation | Marks intervals out of date when an anchor changes                              |
| M5 Propagation        | Python service | POST /v1/propagate per interval, with frames and trusted masks attached         |
| M5 Propagation        | M6 Quality     | Passes each interval’s U and A for scoring and flagging                         |
| M7 Review             | M5 Propagation | Starts a re-propagation job for the interval between the nearest trusted frames |
| M8 Version & Approval | M5, M4, M7     | Checks no job is active, nothing is out of date and every flag is decided       |
| M9 Export             | M8             | Reads approved versions only                                                    |

5.5 Internal Interfaces

```csharp
public interface IPropagationService
{
    Task<PropagationResult> PropagateAsync(PropagationRequest request,
        IProgress<PropagationProgress>? progress, CancellationToken ct);
    Task<PropagationServiceStatus> GetStatusAsync(CancellationToken ct); // model, device, ready
}

public record PropagationRequest(Guid RequestId, Guid LoopId, int Start, int End,
    IReadOnlyList<FrameFile> Frames, IReadOnlyList<TrustedMask> Trusted,
    string ModelId, TargetStructure Structure);
```

RemotePythonPropagationService reads the interval’s frames and trusted masks from storage and sends them in one multipart request; the reply carries the masks with U and A per frame. The two processes share no folder, so the Python service can run on the same PC, under WSL2, on the team’s Mac or on a school server. An ONNX Runtime implementation can be added later behind the same interface. Other interfaces: IArtifactStore (frames, masks, versions), IFrameDecoder, IAuditLogger.

6\. Class Design

6.1 Class Identification

|                         |                                                                                                                                                                              |
|-------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Type**                | **Classes**                                                                                                                                                                  |
| **Entity**              | User, Dataset, AnnotationTask, CineLoop, Frame, AnchorFrame, Annotation, AnnotationRevision, PropagationJob, FrameResult, AnnotationSetVersion, ReviewDecision, ModelVersion |
| **Service**             | AnnotationService, PropagationJobService, PropagationJobWorker, QualityAssessmentService, ReviewService, SubmissionService, ApprovalService, ExportService                   |
| **Interface / adapter** | IPropagationService → RemotePythonPropagationService; IArtifactStore → FileArtifactStore; AppDbContext                                                                       |

6.2 Class Responsibilities

|                              |                                                                                                                                          |
|------------------------------|------------------------------------------------------------------------------------------------------------------------------------------|
| **Class**                    | **Responsibility**                                                                                                                       |
| **CineLoop**                 | Holds status and allows only the transitions listed in 6.3; CanEdit() is true only when In progress and the user is the task’s Annotator |
| **AnnotationRevision**       | One immutable saved mask with origin (manual, propagated, expert-corrected), author or model, and file hash                              |
| **PropagationJobWorker**     | Runs queued jobs interval by interval, calls IPropagationService, stores results, never overwrites trusted frames                        |
| **QualityAssessmentService** | Computes R from U and A with the fallback rules, applies the structure’s threshold, sets flag reasons                                    |
| **ReviewService**            | Serves the queue, records decisions and corrections, marks trusted frames, works out the re-propagation interval, returns sets           |
| **ApprovalService**          | Runs the completeness checks, writes the approved version from the submitted version and review revisions, locks the loop                |

6.3 Attributes and Methods

Figure 4 lists the main attributes and methods. Entities hold data and simple rules; services hold the workflow logic and run each state change in one transaction. The cine loop’s status decides who may act and when a new version is written (Figure 3):

|                         |                   |                                                |                      |                                                                                         |
|-------------------------|-------------------|------------------------------------------------|----------------------|-----------------------------------------------------------------------------------------|
| **State**               | **Who acts**      | **Permitted actions**                          | **Next state**       | **Version rule**                                                                        |
| Not started             | Annotator         | Open the loop                                  | In progress          | None                                                                                    |
| In progress             | Annotator         | Edit anchors and masks, propagate, submit      | Under review         | Submit writes Submitted version vN from the working set                                 |
| Under review            | Expert Reviewer   | Accept, correct, re-propagate, return, approve | Returned or Approved | Corrections and re-propagated masks are review revisions linked to vN; vN never changes |
| Returned for correction | Annotator         | Read the reason, reopen                        | In progress          | No new version; reviewer corrections are copied into the working set as trusted frames  |
| Approved                | Manager, Reviewer | View and export only                           | —                    | Approve writes Approved version vN+1 = vN plus review revisions; final                  |

Version numbers count up per loop (for example v1 submitted, v2 submitted after a return, v3 approved), and every version is a complete, read-only snapshot.

<img src="lld/media/f9ba16dae74f2ac43243f58c7180fd09854c55fa.png" title="Figure 3" style="width:6.13542in;height:3.61458in" alt="State diagram: cine loop status and versions" />

**Figure 3.** *State diagram: cine loop status and versions*

6.4 Relationships Between Classes

A task aggregates its cine loops (1 to many). A cine loop is composed of its anchor frames, annotations, propagation jobs and set versions; an annotation is composed of its revisions; a job of its frame results; a set version of its review decisions. RemotePythonPropagationService realises IPropagationService, and PropagationJobWorker depends on that interface and on QualityAssessmentService.

6.5 Class Diagram

<img src="lld/media/89806316e352fbe064255f3a84888a12c7f5685d.png" title="Figure 4" style="width:5.23958in;height:3.54167in" alt="Class diagram" />

**Figure 4.** *Class diagram*

7\. Sequence Design

7.1 Key Interaction Scenarios

|                                                |               |            |
|------------------------------------------------|---------------|------------|
| **Scenario**                                   | **Use cases** | **Figure** |
| Start and run a propagation job                | UC-10, 14, 15 | Figure 5   |
| Review flagged frames and approve              | UC-18, 19, 22 | Figure 6   |
| Correct, reject and re-propagate during review | UC-19, 20     | Figure 8   |

7.2 Sequence Diagram for Major Use Case

<img src="lld/media/8867509d04c538924490e8546752baf2ba837fff.png" title="Figure 5" style="width:3.15625in;height:4.16667in" alt="Sequence diagram: run propagation (UC-10)" />

**Figure 5.** *Sequence diagram: run propagation (UC-10)*

7.3 Message Flow Description

|          |                                                                                       |                                                                                   |
|----------|---------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------|
| **Step** | **Message**                                                                           | **Purpose**                                                                       |
| 1–6      | POST /api/cine-loops/{id}/propagation-jobs → 202 + jobId (or 409)                     | Gate check: every anchor annotated, no active job; the job runs in the background |
| 7–12     | Worker reads frames and masks, sends them with POST /v1/propagate, stores the results | Forward, backward and fused masks with U and A; scores and flags saved            |
| 13–16    | Final job status; client polls GET /api/propagation-jobs/{jobId}                      | Client shows progress, then masks and the reliability strip                       |

7.4 Object Interaction Details

PropagationJobWorker (a background service) claims the job and, for each interval, reads the frames and trusted masks, calls RemotePythonPropagationService, validates the returned masks, and saves frame results, revisions and flags in one transaction. Trusted frames are skipped when results are stored. A failed interval keeps its earlier masks. Re-propagation during review (Figure 8) uses the same path with the interval chosen by ReviewService.

7.5 Sequence Diagram

<img src="lld/media/303e8ad66fb2ea8f2c41c9d34ca93c62f5707881.png" title="Figure 6" style="width:2.73958in;height:3.95833in" alt="Sequence diagram: review and approve (UC-18, UC-22)" />

**Figure 6.** *Sequence diagram: review and approve (UC-18, UC-22)*

8\. Activity Design

8.1 Activity Flow Overview

The workflow splits at submission: the annotation phase (Manager and Annotator, Figure 7) and the review phase (Expert Reviewer, Figure 8). Blue marks Manager actions, green Annotator actions, orange Expert Reviewer actions and purple system actions.

8.2 Activity Diagram for Major Processes

<img src="lld/media/6833d8ca2a415bd042b413b5b31975a05ebff81f.png" title="Figure 7" style="width:1.03125in;height:3.4375in" alt="Activity diagram: annotation phase" />

**Figure 7.** *Activity diagram: annotation phase*

8.3 Decision Points and Branch Conditions

|                         |                                       |                                                                                                                 |
|-------------------------|---------------------------------------|-----------------------------------------------------------------------------------------------------------------|
| **Decision**            | **Condition**                         | **Branches**                                                                                                    |
| Every anchor annotated? | Each anchor has a saved mask          | Yes: propagate. No: keep annotating                                                                             |
| Propagation succeeded?  | Every interval returned a result      | Yes: check and submit. No: retry; earlier masks kept                                                            |
| Score below threshold?  | R(f) &lt; threshold for the structure | Yes: flag frame with reason. No: accept as propagated                                                           |
| Reviewer decision       | Choice for a flagged frame            | Accept or correct: frame trusted. Reject: re-propagate between nearest trusted frames. Anchor wrong: return set |
| All checks pass?        | Five completeness checks              | Yes: approve. No: back to the frames involved                                                                   |

8.4 Parallel and Exception Flows

-   **Parallel:** the forward and backward runs of an interval are independent; propagation runs in the background while the client stays usable; during re-propagation the reviewer can keep deciding frames outside the interval.

-   **Exceptions:** a failed interval keeps its earlier masks and blocks submission until it succeeds; a failed or cancelled re-propagation leaves the earlier review revisions current; a failed completeness check keeps Approve disabled.

8.5 Activity Diagram

<img src="lld/media/14f4c7178db191f06d939d4d6c2e1e89d39e50fa.png" title="Figure 8" style="width:2.67708in;height:4.16667in" alt="Activity diagram: review, correction and re-propagation" />

**Figure 8.** *Activity diagram: review, correction and re-propagation*

9\. Data Design

9.1 Data Objects and Structures

Masks are 8-bit, one-channel PNG files at frame size: 0 = background, 255 = the task’s target structure. The structure is stored on the task and on every annotation, never guessed from the file. CAMUS masks (labels 0–3) are converted with binary = (label == k) × 255, k = 1, 2 or 3. ROI boxes are JSON {x, y, width, height}. Each submitted or approved version is a folder with one mask per frame and a manifest.json listing each frame’s origin, revision, score, flag reason and file hash.

9.2 Database tables / Entities

PostgreSQL 16 through EF Core 8. Frames and masks are files; the database holds their relative paths and hashes.

|                                                    |                                                                           |                                     |
|----------------------------------------------------|---------------------------------------------------------------------------|-------------------------------------|
| **Table**                                          | **Purpose**                                                               | **Key constraints**                 |
| **users**                                          | Accounts and roles                                                        | unique(username)                    |
| **datasets**                                       | Datasets, default threshold per structure, minimum anchors                | unique(name)                        |
| **annotation\_tasks**                              | Target structure, annotation type, assignees, threshold override          | annotator ≠ reviewer                |
| **cine\_loops**                                    | Loop, frame count, size, status, latest version number                    | unique(dataset, source hash)        |
| **frames, anchor\_frames**                         | Decoded frames; anchors per loop                                          | key (loop\_id, frame\_index)        |
| **annotations, annotation\_revisions**             | Current mask per frame and scope (working or review); append-only history | unique(annotation, revision\_no)    |
| **propagation\_jobs, propagation\_frame\_results** | Jobs with intervals; per-frame masks, U, A, R, flags                      | one active job per loop             |
| **annotation\_set\_versions**                      | Submitted and approved versions                                           | unique(loop, number); never updated |
| **review\_decisions, loop\_returns**               | Reviewer decisions and trusted frames; return reasons                     | one decision per frame and version  |
| **model\_versions, export\_jobs, audit\_log**      | Model file used; export packages; who did what                            | audit\_log append-only              |

9.3 Data Dictionary

|                                 |                                                                                                                                                                                    |
|---------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Table**                       | **Key fields (type)**                                                                                                                                                              |
| **annotation\_tasks**           | target\_structure text (LVCavity, Myocardium, LeftAtrium), annotation\_type text (Mask, RoiBox), threshold\_override real NULL, annotator\_id uuid, reviewer\_id uuid, status text |
| **cine\_loops**                 | source\_path text, frame\_count int, width int, height int, frame\_rate real NULL, status text, latest\_version int                                                                |
| **annotation\_revisions**       | revision\_no int, scope text (Working, Review), origin text, mask\_path text, mask\_sha256 text, author\_id uuid NULL, model\_version\_id uuid NULL                                |
| **propagation\_frame\_results** | frame\_index int, fused/forward/backward\_mask\_path text, uncertainty real NULL, agreement real NULL, score real NULL, is\_flagged bool, flag\_reason text                        |
| **review\_decisions**           | set\_version\_id uuid, frame\_index int, decision text (Accepted, Corrected, Repropagated), is\_trusted bool, reviewer\_id uuid, decided\_at timestamptz                           |

9.4 Data Validation Rules

|                   |                                                                                         |
|-------------------|-----------------------------------------------------------------------------------------|
| **Field**         | **Rule**                                                                                |
| **Upload**        | .mpg/.mpeg, PNG/JPEG sequence or .nii.gz; at most 500 MB; 2 to 300 frames of equal size |
| **Threshold**     | Greater than 0 and less than 1; one value per target structure                          |
| **Anchors**       | First and last frame always included (minimum 2); proposal stays within 20% of frames   |
| **Mask**          | Frame size; values only 0 and 255; not empty                                            |
| **ROI box**       | Width and height at least 4 px; fully inside the frame                                  |
| **Task**          | At least one loop; active Annotator and Expert Reviewer; different people               |
| **Return reason** | 10 to 1000 characters                                                                   |

9.5 File / Data Storage Design

```text
{ArtifactRoot}/loops/{loopId}/
    source/                       original upload (read-only)
    frames/000000.png ...         decoded frames
    masks/{frame}/r0001.png       annotation revisions (never changed)
    jobs/{jobId}/fused|fwd|bwd/   propagation outputs
    versions/v{n}/manifest.json   submitted and approved versions + masks/
{ArtifactRoot}/exports/{id}.zip
```

Only the API reads and writes this folder. Each file is written under a temporary name and renamed before its database row is committed. The database and the source/, masks/ and versions/ folders are backed up nightly.

10\. Interface Design

10.1 User Interface Details

The WPF client implements the twelve wireframe screens. A blocked action stays visible but disabled, with its reason; the server checks the same rule again.

|                                                            |                                                                          |
|------------------------------------------------------------|--------------------------------------------------------------------------|
| **Manager screens**                                        | **Annotator and Expert Reviewer screens**                                |
| **1 Sign in:** all roles; suspended accounts refused       | **7 Annotation workspace:** anchors, mask and ROI tools, Run propagation |
| **2 Datasets & tasks:** progress, threshold override       | **8 Quality check & submit:** reliability strip, flags with reasons      |
| **3 Annotator accounts:** accounts and roles               | **9 My reviews:** submitted cases with flagged count                     |
| **4 Settings:** dataset defaults, thresholds per structure | **10 Review flagged frame:** accept, correct, re-propagate, return       |
| **5 Create & assign task:** loops, structure, type, people | **11 Re-propagation:** interval progress, trusted frames, cancel         |
| **6 My tasks** (Annotator): tasks, loops, return reasons   | **12 Completeness & approval:** checks, versions, approve, export        |

10.2 External Interface Design

|                              |                                                                                                                                                                                                                                                                                           |
|------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Interface**                | **Description**                                                                                                                                                                                                                                                                           |
| **Python inference service** | FastAPI with a service key, reachable only from the API, one request at a time. GET /v1/health: model, version, device, ready. POST /v1/propagate: the interval’s frames, trusted masks and parameters in (multipart); masks with U and A out. POST /v1/decode: NIfTI in, PNG frames out. |
| **Model**                    | SAM 2 or MedSAM2 checkpoint for video propagation, or the CAMUS U-Net (camus\_unet.pt) as fallback. Loaded once at start-up; runs on CUDA, Apple MPS or CPU.                                                                                                                              |
| **Files**                    | Import: MPEG/MPG, PNG/JPEG sequences and NIfTI (.nii.gz, as in CAMUS). Export: ZIP with manifest.json, masks and review\_log.csv.                                                                                                                                                         |

10.3 API/Service Interface

REST under /api, JSON, JWT bearer token. Long work returns 202 with a job id. Errors return { code, message, details }.

|                                                |                     |                                           |
|------------------------------------------------|---------------------|-------------------------------------------|
| **Method and path**                            | **Role**            | **Purpose**                               |
| POST /auth/login                               | All                 | Sign in                                   |
| POST /datasets/{id}/cine-loops                 | Manager             | Upload and decode loops                   |
| GET /cine-loops/{id}/frames/{n}/image \| /mask | Assigned users      | Frame and mask PNGs                       |
| PUT /cine-loops/{id}/anchors                   | Annotator           | Save the anchor set                       |
| PUT /cine-loops/{id}/frames/{n}/mask           | Annotator, Reviewer | Save a mask or ROI (new revision)         |
| POST /cine-loops/{id}/propagation-jobs         | Annotator, Reviewer | Start propagation or re-propagation (202) |
| GET \| DELETE /propagation-jobs/{jobId}        | Annotator, Reviewer | Job status; cancel                        |
| POST /cine-loops/{id}/submissions              | Annotator           | Submit the complete set                   |
| POST /cine-loops/{id}/frames/{n}/decision      | Reviewer            | Accept, or reject and re-propagate        |
| POST /cine-loops/{id}/returns \| /approval     | Reviewer            | Return with reason; approve               |
| POST /export-jobs                              | Manager, Reviewer   | Export approved sets                      |

10.4 Input Forms and Output Screens

**Input forms:** the create-task form (screen 5: loops, structure, annotation type, threshold, people, due date) and the drawing tools (screens 7 and 10). **Outputs:** the reliability strip with flag reasons (screen 8), the completeness report and version history (screen 12), and the export package.

11\. Exception and Error Handling Design

11.1 Error Scenarios

|        |                                            |                              |                                        |
|--------|--------------------------------------------|------------------------------|----------------------------------------|
| **ID** | **Scenario**                               | **System response**          | **Message**                            |
| E01    | Wrong credentials or suspended account     | 401                          | Username or password is incorrect.     |
| E02    | Action not allowed for the role or state   | 403 / 409                    | Your role cannot perform this action.  |
| E03    | Undecodable upload or fewer than 2 frames  | File rejected; others stored | loop\_07.mpg could not be decoded.     |
| E04    | Empty mask or box outside the frame        | 400; nothing saved           | The annotation is empty or incomplete. |
| E05    | Propagation with unannotated anchors       | 409                          | Frames 15 and 23 have no mask yet.     |
| E06    | Second job while one is running            | 409                          | A propagation job is already running.  |
| E07    | Model service down, not ready or timed out | Interval failed; masks kept  | Propagation service not available.     |
| E08    | Submission with out-of-date interval       | 409                          | Run propagation again for frames 7–15. |
| E09    | Edit on a submitted or approved loop       | 409                          | This cine loop is read-only.           |
| E10    | Failing approval check, or early export    | 409                          | 1 flagged frame has no decision.       |

11.2 Recovery Mechanisms

|                              |                                                                                          |
|------------------------------|------------------------------------------------------------------------------------------|
| **Mechanism**                | **How it works**                                                                         |
| **Transactions**             | Submission, approval and each interval’s results commit fully or not at all              |
| **Cancel and retry**         | A job can be cancelled between intervals; failed intervals can be retried alone          |
| **Start-up recovery**        | Jobs left running after a crash are marked failed; earlier masks stay current            |
| **Duplicates and auto-save** | Idempotency-Key on job, submission and approval requests; drawings auto-saved every 60 s |

11.3 Logging and Monitoring

The API writes JSON logs (Serilog) with user, loop, job and a request id that is passed to the Python service, so one interval can be traced through both logs; the Python service adds model, device and time per interval. Every state change adds an append-only audit row. When the model service’s health check fails, the client disables Run propagation and says why.
