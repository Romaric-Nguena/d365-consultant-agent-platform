import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// AdminApi en dev : dotnet run --project ../src/D365ConsultantAgent.AdminApi (port fixe 5210).
export default defineConfig({
  plugins: [react()],
  server: {
    proxy: { "/api": "http://localhost:5210" },
  },
});
