@C:\Users\dimas\.codex\RTK.md

## Code only

- Never build, compile, or package this project. The user runs all builds personally.
- Limit work to source code, scripts, configuration, documentation, and static inspection. Do not run the application, tests, build scripts, or commands that generate binaries or bytecode.
- You may write or edit build scripts. Leave execution to the user and provide the command when relevant.

## Distribution size and privacy

- Keep the entire unpacked application below 1,000,000,000 bytes. Aim below 600,000,000 bytes. Keep the size report and hard failure in build.ps1 for every user-initiated build.
- Before proposing a substantial dependency, estimate its installed footprint including transitive dependencies. Prefer ONNX models and a single shared runtime for UI and OCR.
- Never bundle native PaddlePaddle, CUDA libraries, third-party GPU driver packages or original project PDFs. Use system-managed Windows ML providers with ONNX CPU fallback.
- Use extracted Revu templates. Include private reference images and annotations only via the explicit project-data build option.
