import {SolutionDto, SolutionState} from "@/api";
import {colorBetween} from "./JsUtils";
import Utils from "./Utils";
import {grey} from "@mui/material/colors";

const reviewedSymbolSx = {color: "#ffffff", fontWeight: 700}
const reviewStatuses = {
    pending: {
        label: "На проверке", symbol: "?", color: "#d0fcc7", symbolSx: undefined, tone: "warning",
    },
    reviewed: {
        label: "Проверено", symbol: "✓", color: "#2cba00", symbolSx: reviewedSymbolSx, tone: "success",
    },
    revision: {
        label: "Требуется исправить", symbol: "↻", color: "#ff0000", symbolSx: reviewedSymbolSx, tone: "error",
    },
} as const

export default class StudentStatsUtils {

    static getReviewStatus(state: SolutionState | undefined) {
        if (state === SolutionState.NUMBER_3) return reviewStatuses.revision
        if (state === SolutionState.NUMBER_1 || state === SolutionState.NUMBER_2) return reviewStatuses.reviewed
        return reviewStatuses.pending
    }

    static getRatingColor = (rating: number, maxRating: number) =>
        colorBetween(0xff0000, 0x2cba00, Math.min(rating, maxRating) / maxRating * 100)

    static getCellBackgroundColor = (state: SolutionState | undefined,
                                     rating: number | undefined, maxRating: number,
                                     isFirstTry: boolean): string => {
        if (state === SolutionState.NUMBER_0)
            return isFirstTry ? "#d0fcc7" : "#afeeee"
        return rating !== undefined
            ? StudentStatsUtils.getRatingColor(rating, maxRating)
            : "#ffffff"
    }

    static calculateLastRatedSolution(solutions: SolutionDto[]) {
        const ratedSolutions = solutions!.filter(x => x.state !== SolutionState.NUMBER_0)
        return ratedSolutions.slice(-1)[0]
    }

    static calculateLastRatedSolutionInfo(solutions: SolutionDto[], taskMaxRating: number, disabled: boolean = false, isDeferred: boolean = false) {
        const ratedSolutions = solutions!.filter(x => x.state !== SolutionState.NUMBER_0)
        const ratedSolutionsCount = ratedSolutions.length
        const isFirstUnratedTry = ratedSolutionsCount === 0
        const lastSolution = solutions!.slice(-1)[0]
        const lastRatedSolution = ratedSolutions.slice(-1)[0]

        if (lastSolution && (taskMaxRating == null || lastSolution.rating === null) && !disabled && !isDeferred) {
            const review = StudentStatsUtils.getReviewStatus(lastSolution.state)
            return {
                lastRatedSolution, lastSolution, ratedSolutionsCount,
                review,
                solutionsDescription: review.label,
                color: review.color,
            }
        }

        let solutionsDescription: string
        if (disabled)
            solutionsDescription = "Задача недоступна для этого студента"
        else if (isDeferred)
            solutionsDescription = "Задача ещё не опубликована"
        else if (lastSolution === undefined)
            solutionsDescription = "Решение отсутствует"
        else if (isFirstUnratedTry)
            solutionsDescription = "Решение ожидает проверки"
        else if (lastSolution.state !== SolutionState.NUMBER_0)
            solutionsDescription = `${lastSolution.rating}/${taskMaxRating} ${Utils.pluralizeHelper(["балл", "балла", "баллов"], taskMaxRating)}`
        else solutionsDescription = "Последняя оценка — " + `${lastRatedSolution.rating}/${taskMaxRating} ${Utils.pluralizeHelper(["балл", "балла", "баллов"], taskMaxRating)}\nНовое решение ожидает проверки`

        let color: string
        if (disabled || isDeferred)
            color = grey[300]
        else if (lastSolution == undefined)
            color = "#ffffff"
        else
            color = StudentStatsUtils.getCellBackgroundColor(lastSolution.state, lastSolution.rating, taskMaxRating, isFirstUnratedTry)

        return {
            lastRatedSolution: lastRatedSolution,
            color: color,
            ratedSolutionsCount, lastSolution, solutionsDescription
        }
    }
}
