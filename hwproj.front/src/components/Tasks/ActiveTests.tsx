import {FC, useEffect, useState} from "react";
import {Link, NavLink} from "react-router-dom";
import {keyframes} from "@emotion/react";
import {Box, Button, Chip, LinearProgress, Paper, Stack, Tooltip, Typography} from "@mui/material";
import ArrowForwardRoundedIcon from "@mui/icons-material/ArrowForwardRounded";
import CheckCircleRoundedIcon from "@mui/icons-material/CheckCircleRounded";
import RadioButtonUncheckedRoundedIcon from "@mui/icons-material/RadioButtonUncheckedRounded";
import ScheduleRoundedIcon from "@mui/icons-material/ScheduleRounded";
import ReplayRoundedIcon from "@mui/icons-material/ReplayRounded";
import {SolutionState, TaskDeadlineView} from "@/api";
import StudentStatsUtils from "../../services/StudentStatsUtils";
import {CourseTile} from "../Common/CourseTile";
import {isTestWork} from "../Common/HomeworkTags";

const MINUTE = 1000 * 60

// За 10 минут до конца контрольной плашка «краснеет», чтобы студент успел отправить решения
const URGENT_TIME_LEFT = 10 * MINUTE

const BRAND_COLOR = "#3f51b5"
const URGENT_COLOR = "#d32f2f"

interface ActiveTest {
    courseId: number
    courseTitle: string
    homeworkId: number
    publicationDate: Date
    deadlineDate: Date
    tasks: TaskDeadlineView[]
}

// Контрольная — это домашка с тегом, поэтому собираем её задачи из дедлайнов по homeworkId.
// Если у задач разные дедлайны, ориентируемся на ближайший: лучше предупредить раньше, чем опоздать
const groupActiveTests = (taskDeadlines: TaskDeadlineView[]): ActiveTest[] => {
    const tests = new Map<number, ActiveTest>()
    for (const view of taskDeadlines) {
        const deadline = view.deadline
        if (!deadline || view.deadlinePast || !isTestWork(deadline)) continue

        const deadlineDate = new Date(deadline.deadlineDate!)
        const publicationDate = new Date(deadline.publicationDate!)
        const test = tests.get(deadline.homeworkId!)
        if (!test) {
            tests.set(deadline.homeworkId!, {
                courseId: deadline.courseId!,
                courseTitle: deadline.courseTitle ?? "",
                homeworkId: deadline.homeworkId!,
                publicationDate,
                deadlineDate,
                tasks: [view],
            })
            continue
        }
        test.tasks.push(view)
        if (deadlineDate < test.deadlineDate) test.deadlineDate = deadlineDate
        if (publicationDate < test.publicationDate) test.publicationDate = publicationDate
    }
    return [...tests.values()].sort((a, b) => a.deadlineDate.getTime() - b.deadlineDate.getTime())
}

const useNow = (intervalMs: number, enabled: boolean) => {
    const [now, setNow] = useState(() => Date.now())
    useEffect(() => {
        if (!enabled) return
        setNow(Date.now())
        const timer = setInterval(() => setNow(Date.now()), intervalMs)
        return () => clearInterval(timer)
    }, [intervalMs, enabled])
    return now
}

const pad = (value: number) => value.toString().padStart(2, "0")

const formatCountdown = (milliseconds: number) => {
    const totalSeconds = Math.max(0, Math.floor(milliseconds / 1000))
    const hours = Math.floor(totalSeconds / 3600)
    const minutes = Math.floor(totalSeconds % 3600 / 60)
    const seconds = totalSeconds % 60
    return hours > 0
        ? `${hours}:${pad(minutes)}:${pad(seconds)}`
        : `${pad(minutes)}:${pad(seconds)}`
}

const formatTime = (date: Date) => date.toLocaleTimeString(undefined, {hour: "2-digit", minute: "2-digit"})

const pulse = keyframes`
    0% { box-shadow: 0 0 0 0 currentColor; }
    70% { box-shadow: 0 0 0 6px transparent; }
    100% { box-shadow: 0 0 0 0 transparent; }
`

const LiveDot: FC<{ color: string }> = ({color}) => (
    <Box
        component={"span"}
        sx={{
            width: 8,
            height: 8,
            flexShrink: 0,
            borderRadius: "50%",
            color: color,
            backgroundColor: color,
            animation: `${pulse} 1.6s ease-out infinite`,
            "@media (prefers-reduced-motion: reduce)": {animation: "none"},
        }}
    />
)

const getTaskStatus = (view: TaskDeadlineView) => {
    const {solutionState, rating} = view
    const maxRating = view.deadline?.maxRating
    if (solutionState == null)
        return {
            title: "Решение не отправлено",
            icon: <RadioButtonUncheckedRoundedIcon/>,
            color: "text.disabled",
        }
    if (solutionState === 0) //POSTED
        return {
            title: "Решение отправлено, ожидает проверки",
            icon: <ScheduleRoundedIcon/>,
            color: "info.main",
        }
    if (maxRating == null || rating == null) {
        const requiresRevision = solutionState === SolutionState.NUMBER_3
        return {
            title: StudentStatsUtils.reviewLabel(solutionState),
            icon: requiresRevision ? <ReplayRoundedIcon/> : <CheckCircleRoundedIcon/>,
            color: requiresRevision ? "error.main" : "success.main",
        }
    }
    return {
        title: `Решение проверено: ${rating}/${maxRating}`,
        icon: <CheckCircleRoundedIcon/>,
        color: "success.main",
    }
}

const taskChipSx = {
    height: 30,
    maxWidth: "100%",
    borderRadius: "10px",
    borderColor: "#d5d9e6",
    backgroundColor: "#fff",
    color: "#212529",
    fontWeight: 500,
    transition: "background-color .15s, border-color .15s",
    "& .MuiChip-label": {px: 1, fontSize: "0.8125rem"},
    "& .MuiChip-icon": {fontSize: 17, ml: 0.75, mr: -0.25},
    // Bootstrap подчёркивает и перекрашивает ссылки на hover — чип не должен вести себя как текстовая ссылка
    "&:hover, &:focus": {
        color: "#212529",
        textDecoration: "none",
        borderColor: "#a8b0d8",
    },
    "&.MuiChip-clickable:hover": {backgroundColor: "#f3f4fb"},
}

const TaskChip: FC<{ view: TaskDeadlineView }> = ({view}) => {
    const deadline = view.deadline!
    const status = getTaskStatus(view)
    return (
        <Tooltip arrow title={status.title}>
            <Chip
                component={NavLink}
                to={`/courses/${deadline.courseId}/homeworks?taskId=${deadline.taskId}`}
                clickable
                variant={"outlined"}
                icon={status.icon}
                label={deadline.taskTitle}
                sx={{...taskChipSx, "& .MuiChip-icon": {...taskChipSx["& .MuiChip-icon"], color: status.color}}}
            />
        </Tooltip>
    )
}

const ActiveTestCard: FC<{ test: ActiveTest, now: number }> = ({test, now}) => {
    const deadlineTime = test.deadlineDate.getTime()
    const startTime = test.publicationDate.getTime()
    const timeLeft = deadlineTime - now
    const isUrgent = timeLeft <= URGENT_TIME_LEFT
    const accentColor = isUrgent ? URGENT_COLOR : BRAND_COLOR
    const progress = deadlineTime > startTime
        ? Math.min(100, Math.max(0, (now - startTime) * 100 / (deadlineTime - startTime)))
        : 100

    const solvedCount = test.tasks.filter(x => x.solutionState != null).length
    const minutesLeft = Math.ceil(timeLeft / MINUTE)

    return (
        <Paper
            variant={"outlined"}
            component={"section"}
            aria-label={`Контрольная работа на курсе ${test.courseTitle}`}
            sx={{
                position: "relative",
                overflow: "hidden",
                borderRadius: "14px",
                borderColor: isUrgent ? "#f1c0c0" : "#c5cae9",
                background: isUrgent
                    ? "linear-gradient(135deg, #fff5f5 0%, #ffffff 65%)"
                    : "linear-gradient(135deg, #f3f5ff 0%, #ffffff 65%)",
                // Цветная полоса слева отличает плашку от обычных карточек и подсвечивает срочность
                boxShadow: `inset 4px 0 0 ${accentColor}`,
                transition: "border-color .3s, background .3s, box-shadow .3s",
                pl: {xs: 2.25, sm: 3},
                pr: {xs: 2, sm: 2.5},
                py: {xs: 2, sm: 2.25},
            }}
        >
            <Stack direction={"row"} spacing={2} alignItems={"flex-start"}>
                <Box sx={{display: {xs: "none", sm: "block"}}}>
                    <CourseTile name={test.courseTitle} size={48}/>
                </Box>
                <Box sx={{flexGrow: 1, minWidth: 0}}>
                    <Stack direction={"row"} spacing={1} alignItems={"center"}>
                        <LiveDot color={accentColor}/>
                        <Typography
                            component={"span"}
                            sx={{
                                fontSize: "0.75rem",
                                fontWeight: 600,
                                letterSpacing: "0.06em",
                                textTransform: "uppercase",
                                color: accentColor,
                            }}
                        >
                            Идёт контрольная работа
                        </Typography>
                    </Stack>
                    <Typography
                        component={"h2"}
                        sx={{fontSize: "1.15rem", fontWeight: 600, lineHeight: 1.3, m: 0, mt: 0.5, wordBreak: "break-word"}}
                    >
                        {test.courseTitle}
                    </Typography>
                    <Typography variant={"body2"} sx={{color: "text.secondary", mt: 0.25}}>
                        Отправлено решений: {solvedCount} из {test.tasks.length}
                    </Typography>
                </Box>
                <Box
                    role={"timer"}
                    aria-label={`До конца контрольной осталось ${minutesLeft} мин.`}
                    sx={{flexShrink: 0, textAlign: "right"}}
                >
                    <Typography variant={"caption"} sx={{display: "block", color: "text.secondary", lineHeight: 1.4}}>
                        До конца
                    </Typography>
                    <Typography
                        component={"div"}
                        sx={{
                            fontSize: {xs: "1.5rem", sm: "1.75rem"},
                            fontWeight: 600,
                            lineHeight: 1.15,
                            fontVariantNumeric: "tabular-nums",
                            color: isUrgent ? URGENT_COLOR : "#212529",
                            transition: "color .3s",
                        }}
                    >
                        {formatCountdown(timeLeft)}
                    </Typography>
                    <Typography variant={"caption"} sx={{display: "block", color: "text.secondary", lineHeight: 1.4}}>
                        Конец в {formatTime(test.deadlineDate)}
                    </Typography>
                </Box>
            </Stack>

            <LinearProgress
                variant={"determinate"}
                value={progress}
                aria-label={"Прошедшее время контрольной"}
                sx={{
                    mt: 1.75,
                    height: 6,
                    borderRadius: "3px",
                    backgroundColor: isUrgent ? "#f8dede" : "#e3e6f5",
                    "& .MuiLinearProgress-bar": {backgroundColor: accentColor, borderRadius: "3px"},
                }}
            />

            <Stack
                direction={{xs: "column", sm: "row"}}
                spacing={{xs: 1.5, sm: 2}}
                alignItems={{xs: "stretch", sm: "center"}}
                sx={{mt: 1.75}}
            >
                <Stack direction={"row"} flexWrap={"wrap"} sx={{flexGrow: 1, minWidth: 0, gap: 1}}>
                    {test.tasks.map(view => <TaskChip key={view.deadline!.taskId} view={view}/>)}
                </Stack>
                <Button
                    component={Link}
                    to={`/courses/${test.courseId}?homeworkId=${test.homeworkId}`}
                    variant={"contained"}
                    disableElevation
                    endIcon={<ArrowForwardRoundedIcon/>}
                    sx={{
                        flexShrink: 0,
                        alignSelf: {xs: "stretch", sm: "center"},
                        borderRadius: "10px",
                        px: 2,
                        textTransform: "none",
                        fontWeight: 500,
                        whiteSpace: "nowrap",
                        backgroundColor: accentColor,
                        "&:hover, &:focus": {color: "#fff", textDecoration: "none"},
                        "&:hover": {backgroundColor: isUrgent ? "#b71c1c" : "#303f9f"},
                    }}
                >
                    Перейти к контрольной
                </Button>
            </Stack>
        </Paper>
    )
}

const ActiveTests: FC<{ taskDeadlines: TaskDeadlineView[] }> = ({taskDeadlines}) => {
    const tests = groupActiveTests(taskDeadlines)
    const now = useNow(1000, tests.length > 0)
    // Пока страница открыта, сервер не пересчитывает deadlinePast — прячем закончившиеся контрольные сами
    const activeTests = tests.filter(x => x.deadlineDate.getTime() > now)

    if (activeTests.length === 0) return null

    return (
        <Stack spacing={1.5}>
            {activeTests.map(test => <ActiveTestCard key={test.homeworkId} test={test} now={now}/>)}
        </Stack>
    )
}

export default ActiveTests
