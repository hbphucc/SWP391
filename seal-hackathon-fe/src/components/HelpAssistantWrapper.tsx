"use client";
import dynamic from "next/dynamic";

const HelpAssistant = dynamic(() => import("./HelpAssistant"), { 
  ssr: false, 
  loading: () => null 
});

export default function HelpAssistantWrapper() {
  return <HelpAssistant />;
}
