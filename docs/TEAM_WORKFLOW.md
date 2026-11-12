# Team workflow

## Branches
- `main`: the reviewed, working version.
- `feature/<short-task-name>`, `fix/<...>`, `data/<...>`: one branch per task, merged into `main` by Pull Request.

## Each member's workflow
```bash
git clone https://github.com/Shahnawaz2024/Uncertainty-Aware-AI-Assisted-Annotation-of-Ultrasound-Cine-Loops.git
cd Uncertainty-Aware-AI-Assisted-Annotation-of-Ultrasound-Cine-Loops
git switch main
git pull origin main
git switch -c feature/your-task
```

After editing and testing, stage the files you changed by name (`data/` is not git-ignored on every branch, so
`git add .` can pick up dataset files):
```bash
git add path/to/changed_file another/file
git commit -m "Describe the change"
git push -u origin feature/your-task
```

Then open a Pull Request from `feature/your-task` into `main` and ask a teammate to review it before merging.

## Before opening a Pull Request
```bash
python -m pytest                        # Python: src/ultrasound and the inference service
dotnet test backend/EchoWave.sln        # .NET: domain, infrastructure and API
```

## Collaboration rules
- Do not commit directly to `main`.
- Pull the latest `main` before starting a task.
- Keep Pull Requests focused and reasonably small.
- Discuss changes to shared interfaces (API endpoints, the inference service contract, the database schema) first.
- Never commit `.env` files, passwords, tokens, student IDs, models or patient data.
- Do not commit `.venv/`, `bin/` or `obj/`.
- Only the repository owner changes repository settings.
