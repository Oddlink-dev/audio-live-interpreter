import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./App";
import "./index.css";

const params = new URLSearchParams(window.location.search);
document.documentElement.dataset.view =
  params.get("view") === "bar" ? "bar" : "main";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
