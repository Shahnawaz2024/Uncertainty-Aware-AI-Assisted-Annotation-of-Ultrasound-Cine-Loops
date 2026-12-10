# EchoWave desktop: what happens after each click

The WPF client calls only the EchoWave API (`http://localhost:5278/api/`, or `ECHOWAVE_API_URL`). Start the database,
the inference service and the API first (see the repository README). There are two roles (DECISIONS 37): the
**Manager** and the **Annotator**. The Annotator draws, runs the AI and checks the frames it flags; the Manager
approves or returns each loop and exports.

## 1. Sign in

Username and password; the account decides the role. In Development the API creates `manager` and `annotator` with the
passwords in the API's user secrets.

- Manager → **Datasets & tasks**
- Annotator → **My tasks**

## 2. Manager

Sidebar: **Datasets & tasks**, **Approvals**, **Annotator accounts**, **Model evaluation**, **Settings**, **Sign out**.

- **Datasets & tasks.** Datasets, every task with its Annotator, threshold, status and loop count.
  **New task** opens the task form; **Export approved loops from selected task** saves a ZIP.
- **New task.** Dataset (or a new one), task name, structure, the Annotator, an optional reliability threshold, and
  the cine files (NIfTI, MP4, AVI, MPEG). **Upload and assign** uploads them and creates the task.
- **Approvals.** Every assigned loop with its version, flagged frames, how many of them the Annotator has decided, and
  a status: *Annotator checking*, *Ready for approval*, *Returned*, *Approved*, *Not submitted*. Filter chips at the top.
  - **View frames** opens the frame browser read-only (scores, flag reasons, decisions).
  - **Completeness and approval** shows the five checks and the version history. **Approve and lock** is enabled when
    every check passes (every flagged frame decided, nothing running). **Return for correction** needs a reason of
    10 to 1000 characters and sends the loop back to the Annotator. **Export this loop** works once it is approved.
- **Annotator accounts.** Create, edit, suspend, reactivate and reset passwords.
- **Model evaluation.** The model's measured results; **Settings**: model and each dataset's thresholds.

## 3. Annotator

Top bar: **My tasks**, **Open annotation workspace**, **Quality check & submit**, **Check flagged frames**, **Sign out**.

- **My tasks.** Task cards and every assigned loop. The action follows the loop's status: *Open* (not started, in
  progress, returned), *Check flags* (submitted), *View* (approved). A returned loop shows the Manager's reason.
- **Annotation workspace.**
  - Opening a loop for the first time saves the AI's anchors: an optimal algorithm (dynamic programming) picks the
    fewest frames that leave no frame far, in heart motion, from the anchor it is filled in from (2 on most CAMUS half
    cycles, more on longer or uneven loops). They need not include the first or last frame. **Use the AI's anchors again** restores them.
  - **Add as anchor** / **Remove anchor** (while at least 2 remain); draw a closed outline on each anchor; moving to the
    next anchor saves the drawing.
  - **Run propagation** (enabled when every anchor is drawn) shows progress frame by frame: anchors dark, finished frames
    green, the frame being worked on blue, waiting frames grey, with a count, a bar and the time left.
- **Quality check & submit.** Threshold, flagged and unflagged counts, mean reliability, the score of every frame and the
  flagged list. **Submit and check the flagged frames** writes version vN (it never changes) and opens the frame browser.
- **Check flagged frames.** Flagged frames first, lowest score first, each with its mask, scores and flag reason; filters
  *Flagged*, *Normal*, *All*.
  - **Save correction** (draw the true edge; **Remove painted area from mask** cuts away extra area). The frame becomes
    trusted.
  - **Accept propagated frame**: the frame becomes trusted.
  - **Reject and re-propagate**: the AI redoes the frames between the nearest trusted frames, shown frame by frame; the
    rejected frame comes back to the queue.
  - When every flagged frame has a decision the loop waits for the Manager. Anchors and the working set stay locked until
    the Manager returns the loop.

## 4. After approval

The approved loop is locked (version vN+1 = vN plus the corrections). The Manager exports it: a ZIP with `manifest.json`,
one mask PNG per frame and `review_log.csv`.
