# EchoWave Frontend: What happens after each click

This is a **prototype workflow**. The buttons change screens and update local demo state. The ASP.NET Core API is not required to demonstrate the UI yet.

## 1. Sign in

The Sign In screen has only **Username** and **Password**, matching the wireframe. There is no role selector.

Demo usernames:

- `a.karim` → Manager
- `l.fatima` → Annotator
- `n.more` → Expert Reviewer

Password is accepted in prototype mode.

### After clicking Sign in

- Manager → **Datasets & tasks**
- Annotator → **My tasks**
- Expert Reviewer → **My reviews**

The role is determined by the account; the user cannot change it on the sign-in screen.

---

## 2. Manager workflow

### Datasets & tasks

- **New task** → opens **Create & assign task**.
- Manager can move to **Annotator accounts** or **Settings** from the sidebar.

### Create & assign task

- Select cine loops, annotation type, reliability threshold, annotator, reviewer and due date.
- **Create and assign** → adds a demo task and returns to **Datasets & tasks**.

### Annotator accounts

- **New account** and **Suspend account** show prototype actions. Real account creation/suspension will call the backend API.

### Settings

- **Save changes** → saves the current prototype settings locally for the current UI session.

---

## 3. Annotator workflow

### My tasks

- **Open loop_004** → opens **Annotation workspace**.
- Double-clicking a cine-loop row also opens the workspace.

### Annotation workspace

The main screen contains:

- Ultrasound image area
- Brush tool
- Eraser/clear tool
- Select/pan-style tool
- Zoom placeholder action
- Current frame information
- Anchor list
- Timeline

### Frame selection

Moving the timeline changes the current frame and rebuilds the workspace around that frame.

### Anchors chosen by the AI

Opening a loop for the first time saves the AI's anchors: about one per 10 frames, placed so they split the video's
motion into equal parts. They need not include the first or last frame. **Use the AI's anchors again** replaces the
current anchors with the AI's proposal.

### Add as anchor

If the current frame is not already an anchor:

**Add as anchor** → adds that frame to the anchor list.

### Remove anchor

**Remove anchor** → removes the current frame from the anchor list and removes its manual annotation state. Any anchor
can be removed while at least 2 remain.

### Annotate anchor

For an anchor marked **Awaiting annotation**:

**Annotate** → moves to that frame.

Use the brush on the canvas, then click:

**Save annotation** → marks that anchor as annotated.

### Propagation gate

Propagation is disabled until **every selected anchor has an annotation**.

When all anchors are annotated:

**Run propagation** → starts the propagation job and shows it frame by frame: anchors dark, finished frames green, the frame being worked on blue, waiting frames grey, with a count, a bar and the time left. When the job succeeds, **Quality check & submit** opens.

---

## 4. Quality check workflow

The screen shows:

- Reliability threshold
- Number of flagged frames
- Number above threshold
- Mean reliability
- Reliability bars across the cine-loop
- Flagged-frame list

### Save and close

Returns to the annotation workspace.

### Submit annotation set for review

Enabled after propagation completes.

Clicking it:

1. Marks the set as submitted.
2. Treats the working version as immutable v1.
3. Moves the demonstration to the Expert Reviewer workflow.
4. Opens **My reviews**.

---

## 5. Expert Reviewer workflow

### My reviews

- **Continue loop_004** → opens **Review flagged frame**.
- Double-clicking a review row also opens the flagged-frame review screen.

### Review flagged frame

The reviewer can select any of the four flagged frames.

For the selected frame the screen shows:

- Reliability
- Model uncertainty
- Forward/backward agreement
- Annotation origin
- Anchor interval

### Save correction and continue

The reviewer draws on the correction canvas and clicks:

**Save correction and continue**

The current flagged frame becomes **Corrected by you · verified** and the next unreviewed flagged frame opens.

### Accept as propagated

Marks the current flagged frame as accepted and opens the next unreviewed flagged frame.

### Reject and re-propagate 07–15

Opens **Re-propagation in progress**.

### Return whole set to annotator

Returns the set to the annotator and unlocks the annotator workflow in the prototype.

---

## 6. Re-propagation workflow

The screen displays the affected interval and progress information, including the frame strip of that interval (done, working, waiting).

### Complete re-propagation (demo)

Simulates the AI run completing, rescoring the regenerated interval and placing the affected frame back into the review queue.

### Cancel run

Returns to flagged-frame review.

---

## 7. Completeness & approval

The screen checks:

- Every frame has an annotation.
- Every flagged frame has a reviewer decision.
- Reviewer/timestamp information exists for decisions.
- Origin is recorded for every frame.
- No propagation run is active.

### Approve loop_004

The button is enabled only when all flagged frames have decisions and no re-propagation is running.

Clicking it:

1. Approves the loop.
2. Represents creation/locking of approved version v2.
3. Unlocks Export.

### Export set

Disabled before approval.

After approval:

**Export set** → simulates export of the completed annotation set.

---

## 8. Backend integration later

The current UI uses demo state. Replace the prototype actions with calls to the existing ASP.NET Core API for:

- Authentication and role retrieval
- Dataset/task loading
- Task creation/assignment
- Frame loading
- Anchor annotation save
- Propagation start/status
- Reliability and flagged-frame results
- Annotation submission
- Reviewer decisions/corrections
- Re-propagation
- Completeness checks
- Approval
- Export
